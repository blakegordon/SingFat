namespace SingFat.Diagnostics;

/// <summary>
/// Pluggable diagnostic trace sink replacing Singularity's <c>DebugStub.Print</c> and <c>Tracing.Log</c>.
/// Silent by default when <see cref="Sink"/> is <see langword="null"/>.
/// </summary>
[ExcludeFromMethodTrace]
public static class FatTrace
{
    public static Action<FatTraceLevel, string>? Sink { get; set; }

    public static FatTraceLevel MinimumLevel { get; set; } = FatTraceLevel.Debug;

    internal static bool IsEnabled(FatTraceLevel level) =>
        level != FatTraceLevel.None && Sink is not null && level <= MinimumLevel;

    internal static void Log(FatTraceLevel level, string message)
    {
        Action<FatTraceLevel, string>? sink = Sink;
        if (sink is not null && level != FatTraceLevel.None && level <= MinimumLevel)
        {
            sink(level, message);
        }
    }
}
