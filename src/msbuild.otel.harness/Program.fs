open msbuild.otel

open OpenTelemetry.Exporter
open System
open System.CommandLine
open System.IO

let root =
    RootCommand("Exports OpenTelemetry traces, metrics, and logs from MSBuild binary logs.")

let fileArgument = Argument<FileInfo>("logFile")
fileArgument.Description <- "The MSBuild binary log to parse"
fileArgument.Arity <- ArgumentArity.ExactlyOne
root.Arguments.Add fileArgument

let serviceNameOption = Option<string>("--serviceName", [||])
serviceNameOption.Description <- "The OpenTelemetry service name to use for the spans."
serviceNameOption.DefaultValueFactory <- fun _ -> "msbuild"
root.Options.Add serviceNameOption

let consoleOption = Option<bool>("--console", [||])
consoleOption.Description <- "Write the exported telemetry to the console."
consoleOption.Arity <- ArgumentArity.Zero
root.Options.Add consoleOption

let oltpEndpointOption = Option<string>("--oltp-endpoint", [||])
oltpEndpointOption.Description <- "The OTLP endpoint to export telemetry to."
oltpEndpointOption.Arity <- ArgumentArity.ExactlyOne
root.Options.Add oltpEndpointOption

let oltpHeaderOption = Option<string []>("--oltp-header", [||])

oltpHeaderOption.Description <-
    "Allows for adding arbitrary headers in a key=value format. Use this option multiple times for multiple header values."

oltpHeaderOption.Arity <- ArgumentArity.ZeroOrMore
oltpHeaderOption.AllowMultipleArgumentsPerToken <- false
root.Options.Add oltpHeaderOption

let createMinimumDurationOption () =
    let option = Option<string>("--min-span-duration-ms", [||])

    option.Description <-
        "Omit spans shorter than this many milliseconds. Failed spans and the build span are always exported."

    option.Validators.Add (fun result ->
        if (SpanDuration.tryParseMilliseconds (result.GetValueOrDefault<string>()))
            .IsNone then
            result.AddError "--min-span-duration-ms must be a non-negative number of milliseconds.")

    option

let minimumDuration (parseResult: ParseResult) (option: Option<string>) =
    parseResult.GetValue option
    |> Option.ofObj
    |> Option.bind SpanDuration.tryParseMilliseconds

let minimumDurationOption = createMinimumDurationOption ()
root.Options.Add minimumDurationOption

let createSignalOption name signal =
    let option = Option<bool>($"--{name}", [||])
    option.Description <- $"Export {signal}. Use '--{name} false' to disable them. The default is true."
    option.Arity <- ArgumentArity.ZeroOrOne
    option.DefaultValueFactory <- fun _ -> true
    option

type SignalOptions =
    { Traces: Option<bool>
      Metrics: Option<bool>
      Logs: Option<bool> }

    static member Create() =
        { Traces = createSignalOption "traces" "trace spans"
          Metrics = createSignalOption "metrics" "duration and diagnostic metrics"
          Logs = createSignalOption "logs" "errors and warnings as log records" }

    member x.AddTo(command: Command) =
        command.Options.Add x.Traces
        command.Options.Add x.Metrics
        command.Options.Add x.Logs

    member x.Signals(parseResult: ParseResult) : Signals =
        { Traces = parseResult.GetValue x.Traces
          Metrics = parseResult.GetValue x.Metrics
          Logs = parseResult.GetValue x.Logs }

let signalOptions = SignalOptions.Create()
signalOptions.AddTo root

let noSignalsError =
    "Traces, metrics, and logs are all disabled. Enable at least one signal."


let version =
    string (
        Reflection.Assembly.GetExecutingAssembly().GetName()
            .Version
    )

root.SetAction (fun parseResult ->
    let filePath = parseResult.GetRequiredValue fileArgument
    let signals = signalOptions.Signals parseResult

    if not signals.Any then
        Console.Error.WriteLine noSignalsError
        1
    elif not filePath.Exists then
        Console.Error.WriteLine($"MSBuild binary log '{filePath.FullName}' does not exist.")
        1
    else
        match BuildContext.fromEnvironment () with
        | Error message ->
            Console.Error.WriteLine message
            2
        | Ok buildContext ->
            let serviceName = parseResult.GetValue serviceNameOption
            let useConsole = parseResult.GetValue consoleOption
            let useOtlp = not (isNull (parseResult.GetResult oltpEndpointOption))

            let oltpHeaders =
                parseResult.GetValue oltpHeaderOption
                |> Option.ofObj
                |> Option.defaultValue [||]

            let configureOtlp (o: OtlpExporterOptions) =
                o.Endpoint <- Uri(parseResult.GetValue oltpEndpointOption)
                o.Headers <- String.concat "," oltpHeaders

            use exporters =
                Export.create buildContext signals serviceName version useConsole useOtlp configureOtlp

            match FilteredReplay.read filePath.FullName with
            | Ok build ->
                minimumDuration parseResult minimumDurationOption
                |> Option.defaultValue TimeSpan.Zero
                |> fun minimum -> Export.upload buildContext exporters minimum build

                0
            | Error message ->
                Console.Error.WriteLine($"Could not read MSBuild binary log '{filePath.FullName}': {message}")

                1)

let logger =
    Command("logger", "Print the MSBuild logger argument for the bundled OpenTelemetry logger.")

let loggerConsoleOption = Option<bool>("--console", [||])
loggerConsoleOption.Description <- "Export telemetry to the console instead of OTLP."
logger.Options.Add loggerConsoleOption
let loggerMinimumDurationOption = createMinimumDurationOption ()
logger.Options.Add loggerMinimumDurationOption
let loggerProfileEvaluationOption = Option<bool>("--profile-evaluation", [||])

loggerProfileEvaluationOption.Description <- "Ask MSBuild to profile project evaluation. This slows evaluation."

logger.Options.Add loggerProfileEvaluationOption
let loggerSignalOptions = SignalOptions.Create()
loggerSignalOptions.AddTo logger
root.Subcommands.Add logger

logger.SetAction (fun parseResult ->
    let assemblyPath =
        Path.Combine(AppContext.BaseDirectory, "logger", "msbuild.otel.dll")

    let signals = loggerSignalOptions.Signals parseResult

    if not signals.Any then
        Console.Error.WriteLine noSignalsError
        1
    elif not (File.Exists assemblyPath) then
        Console.Error.WriteLine($"The bundled logger was not found at '{assemblyPath}'. Reinstall the msbsl-otel tool.")
        1
    elif
        assemblyPath.IndexOfAny([| ','; ';'; '"'; '\r'; '\n' |])
        >= 0
    then
        Console.Error.WriteLine(
            "The logger path contains a character that MSBuild cannot read in a logger declaration. Install the tool in a different directory."
        )

        1
    else
        let parameters =
            [ if parseResult.GetValue loggerConsoleOption then
                  "console"
              match minimumDuration parseResult loggerMinimumDurationOption with
              | Some minimum -> $"{SpanDuration.LoggerParameterName}={SpanDuration.formatMilliseconds minimum}"
              | None -> ()
              if parseResult.GetValue loggerProfileEvaluationOption then
                  "ProfileEvaluation"
              if not signals.Traces then
                  "Traces=false"
              if not signals.Metrics then
                  "Metrics=false"
              if not signals.Logs then "Logs=false" ]
            |> List.map (fun parameter -> ";" + parameter)
            |> String.concat ""

        printfn $"-logger:msbuild.otel.LiveLogger,{assemblyPath}{parameters}"
        0)

[<EntryPoint>]
let main argv = root.Parse(argv).Invoke()
