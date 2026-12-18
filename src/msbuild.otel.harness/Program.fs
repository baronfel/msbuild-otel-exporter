open msbuild.otel

open OpenTelemetry.Exporter
open System
open System.CommandLine
open System.IO

let root =
    RootCommand("Exports OpenTelemetry spans from MSBuild binary logs.")

let fileArgument = Argument<FileInfo>("logFile")
fileArgument.Description <- "The MSBuild binary log to parse"
fileArgument.Arity <- ArgumentArity.ExactlyOne
root.Arguments.Add fileArgument

let serviceNameOption = Option<string>("--serviceName", [||])
serviceNameOption.Description <- "The OpenTelemetry service name to use for the spans."
serviceNameOption.DefaultValueFactory <- fun _ -> "msbuild"
root.Options.Add serviceNameOption

let consoleOption = Option<bool>("--console", [||])
consoleOption.Description <- "Log the emitted spans to the console"
consoleOption.Arity <- ArgumentArity.Zero
root.Options.Add consoleOption

let oltpEndpointOption = Option<string>("--oltp-endpoint", [||])
oltpEndpointOption.Description <- "The OpenTelemetry endpoint to use for the spans."
oltpEndpointOption.Arity <- ArgumentArity.ExactlyOne
root.Options.Add oltpEndpointOption

let oltpHeaderOption = Option<string []>("--oltp-header", [||])

oltpHeaderOption.Description <-
    "Allows for adding arbitrary headers in a key=value format. Use this option multiple times for multiple header values."

oltpHeaderOption.Arity <- ArgumentArity.ZeroOrMore
oltpHeaderOption.AllowMultipleArgumentsPerToken <- false
root.Options.Add oltpHeaderOption


let version =
    string (
        Reflection.Assembly.GetExecutingAssembly().GetName()
            .Version
    )

root.SetAction (fun parseResult ->
    let filePath = parseResult.GetRequiredValue fileArgument

    if not filePath.Exists then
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

            let configureOtlp =
                Action<OtlpExporterOptions> (fun o ->
                    o.Endpoint <- Uri(parseResult.GetValue oltpEndpointOption)
                    o.Headers <- String.concat "," oltpHeaders)

            use provider =
                Export.createProvider buildContext serviceName version useConsole useOtlp configureOtlp

            match FilteredReplay.read filePath.FullName with
            | Ok build ->
                Export.upload buildContext provider build
                0
            | Error message ->
                Console.Error.WriteLine(
                    $"Could not read MSBuild binary log '{filePath.FullName}': {message}"
                )

                1)

let logger =
    Command("logger", "Print the MSBuild logger argument for the bundled OpenTelemetry logger.")

let loggerConsoleOption = Option<bool>("--console", [||])
loggerConsoleOption.Description <- "Export spans to the console instead of OTLP."
logger.Options.Add loggerConsoleOption
root.Subcommands.Add logger

logger.SetAction (fun parseResult ->
    let assemblyPath =
        Path.Combine(AppContext.BaseDirectory, "logger", "msbuild.otel.dll")

    if not (File.Exists assemblyPath) then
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
            if parseResult.GetValue loggerConsoleOption then
                ";console"
            else
                ""

        printfn $"-logger:msbuild.otel.LiveLogger,{assemblyPath}{parameters}"
        0)

[<EntryPoint>]
let main argv = root.Parse(argv).Invoke()
