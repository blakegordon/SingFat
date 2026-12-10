using SingFat.Diagnostics;

namespace SingFat.Tests;

/// <summary>
/// A <see cref="FactAttribute"/> that is skipped unless the <c>SingFat</c> assembly was IL-instrumented
/// (Debug builds; see <c>WeaveMethodTracing</c> in <c>SingFat.csproj</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class FactRequiringMethodTracingAttribute : FactAttribute
{
    public FactRequiringMethodTracingAttribute()
    {
        if (!FatMethodTrace.IsInstrumented)
        {
            Skip = "Method tracing is only woven into Debug builds (or with -p:WeaveMethodTracing=true).";
        }
    }
}
