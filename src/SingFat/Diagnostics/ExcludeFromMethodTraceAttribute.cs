namespace SingFat.Diagnostics;

[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method | AttributeTargets.Constructor,
    Inherited = false)]
internal sealed class ExcludeFromMethodTraceAttribute : Attribute;
