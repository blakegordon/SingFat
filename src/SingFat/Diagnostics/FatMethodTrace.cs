namespace SingFat.Diagnostics;

/// <summary>
/// Method-entry tracing hook invoked by build-time IL instrumentation.
/// Independent of <see cref="FatTrace"/> and silent by default when <see cref="Sink"/> is <see langword="null"/>.
/// Port extension (no .sg counterpart); calls are woven in by tools/SingFat.MethodTracer after compilation.
/// </summary>
[ExcludeFromMethodTrace]
public static class FatMethodTrace
{
    /// <summary>
    /// Gets or sets the callback invoked with <c>(typeName, methodName)</c> whenever an instrumented
    /// <c>SingFat</c> method is entered.
    /// </summary>
    public static Action<string, string>? Sink
    {
        get => Volatile.Read(ref field);
        set => Volatile.Write(ref field, value);
    }

    /// <summary>
    /// Gets a value indicating whether method-entry tracing is currently active.
    /// </summary>
    public static bool IsEnabled => Sink is not null;

    /// <summary>
    /// Gets a value indicating whether this build of <c>SingFat</c> was IL-instrumented. Only Debug builds are
    /// (see <c>WeaveMethodTracing</c> in <c>SingFat.csproj</c>); in other builds setting <see cref="Sink"/> has no effect.
    /// </summary>
    public static bool IsInstrumented { get; } =
        typeof(FatMethodTrace).Assembly.IsDefined(typeof(MethodTraceInstrumentedAttribute), inherit: false);

    internal static void Enter(string typeName, string methodName)
    {
        Action<string, string>? sink = Sink;
        sink?.Invoke(typeName, methodName);
    }
}
