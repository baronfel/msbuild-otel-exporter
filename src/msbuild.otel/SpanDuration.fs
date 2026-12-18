namespace msbuild.otel

open System
open System.Globalization

module SpanDuration =
    [<Literal>]
    let LoggerParameterName = "MinSpanDurationMs"

    let tryParseMilliseconds (value: string) =
        match Double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture) with
        | true, milliseconds when
            Double.IsFinite milliseconds
            && milliseconds >= 0.
            && milliseconds
               <= TimeSpan.MaxValue.TotalMilliseconds
            ->
            Some(TimeSpan.FromMilliseconds milliseconds)
        | _ -> None

    let formatMilliseconds (duration: TimeSpan) =
        duration.TotalMilliseconds.ToString("R", CultureInfo.InvariantCulture)
