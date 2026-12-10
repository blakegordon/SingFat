using System.Globalization;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace SingFat.MethodTracer;

internal static class Program
{
    private const string TraceTypeFullName = "SingFat.Diagnostics.FatMethodTrace";
    private const string ExcludeAttributeFullName = "SingFat.Diagnostics.ExcludeFromMethodTraceAttribute";
    private const string InstrumentedAttributeFullName = "SingFat.Diagnostics.MethodTraceInstrumentedAttribute";
    private const string CompilerGeneratedAttributeFullName = "System.Runtime.CompilerServices.CompilerGeneratedAttribute";

    public static int Main(string[] args)
    {
        if (args.Length != 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            Console.Error.WriteLine("Usage: SingFat.MethodTracer <assembly-path>");
            return 2;
        }

        string assemblyPath = Path.GetFullPath(args[0]);
        if (!File.Exists(assemblyPath))
        {
            Console.Error.WriteLine($"SingFat.MethodTracer: assembly not found: '{assemblyPath}'.");
            return 1;
        }

        try
        {
            return WeaveAssembly(assemblyPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or BadImageFormatException)
        {
            Console.Error.WriteLine($"SingFat.MethodTracer error: {ex.Message}");
            return 1;
        }
    }

    private static int WeaveAssembly(string assemblyPath)
    {
        string directory = Path.GetDirectoryName(assemblyPath) ?? ".";
        string pdbPath = Path.ChangeExtension(assemblyPath, ".pdb");
        bool hasPdb = File.Exists(pdbPath);

        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(directory);

        var readerParams = new ReaderParameters
        {
            AssemblyResolver = resolver,
            InMemory = true,
            ReadSymbols = hasPdb,
            SymbolReaderProvider = hasPdb ? new PortablePdbReaderProvider() : null,
        };

        using AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(assemblyPath, readerParams);

        if (HasCustomAttribute(assembly.CustomAttributes, InstrumentedAttributeFullName))
        {
            return 0;
        }

        ModuleDefinition module = assembly.MainModule;
        TypeDefinition traceType = module.GetType(TraceTypeFullName)
            ?? throw new InvalidOperationException($"Type '{TraceTypeFullName}' was not found in '{assemblyPath}'.");

        MethodDefinition isEnabledGetter = traceType.Methods.FirstOrDefault(
            static m => string.Equals(m.Name, "get_IsEnabled", StringComparison.Ordinal) && m.Parameters.Count == 0)
            ?? throw new InvalidOperationException($"Method '{TraceTypeFullName}.get_IsEnabled()' was not found.");

        MethodDefinition enterMethod = traceType.Methods.FirstOrDefault(
            static m => string.Equals(m.Name, "Enter", StringComparison.Ordinal) && m.Parameters.Count == 2)
            ?? throw new InvalidOperationException($"Method '{TraceTypeFullName}.Enter(string, string)' was not found.");

        TypeDefinition instrumentedAttrType = module.GetType(InstrumentedAttributeFullName)
            ?? throw new InvalidOperationException($"Type '{InstrumentedAttributeFullName}' was not found in '{assemblyPath}'.");

        MethodDefinition instrumentedAttrCtor = instrumentedAttrType.Methods.FirstOrDefault(
            static m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 0)
            ?? throw new InvalidOperationException($"Parameterless constructor for '{InstrumentedAttributeFullName}' was not found.");

        int wovenCount = 0;
        foreach (TypeDefinition type in module.Types)
        {
            wovenCount += WeaveTypeRecursive(type, isEnabledGetter, enterMethod);
        }

        assembly.CustomAttributes.Add(new CustomAttribute(instrumentedAttrCtor));

        string tempDllPath = Path.Combine(
            directory,
            $"{Path.GetFileNameWithoutExtension(assemblyPath)}.weaving.dll");
        string tempPdbPath = Path.ChangeExtension(tempDllPath, ".pdb");

        try
        {
            var writerParams = new WriterParameters
            {
                WriteSymbols = hasPdb,
                SymbolWriterProvider = hasPdb ? new PortablePdbWriterProvider() : null,
            };

            assembly.Write(tempDllPath, writerParams);

            File.Move(tempDllPath, assemblyPath, overwrite: true);
            if (hasPdb && File.Exists(tempPdbPath))
            {
                File.Move(tempPdbPath, pdbPath, overwrite: true);
            }
        }
        finally
        {
            DeleteIfExists(tempDllPath);
            DeleteIfExists(tempPdbPath);
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"SingFat.MethodTracer: instrumented {wovenCount} methods in '{Path.GetFileName(assemblyPath)}'."));
        return 0;
    }

    private static int WeaveTypeRecursive(
        TypeDefinition type,
        MethodDefinition isEnabledGetter,
        MethodDefinition enterMethod)
    {
        if (!ShouldInstrumentType(type))
        {
            return 0;
        }

        string formattedTypeName = FormatTypeName(type);
        int count = 0;

        foreach (MethodDefinition method in type.Methods)
        {
            if (ShouldInstrumentMethod(method))
            {
                WeaveMethod(method, formattedTypeName, isEnabledGetter, enterMethod);
                count++;
            }
        }

        foreach (TypeDefinition nested in type.NestedTypes)
        {
            count += WeaveTypeRecursive(nested, isEnabledGetter, enterMethod);
        }

        return count;
    }

    private static bool ShouldInstrumentType(TypeDefinition type)
    {
        if (type.IsInterface || type.IsEnum || string.Equals(type.Name, "<Module>", StringComparison.Ordinal))
        {
            return false;
        }

        if (type.Name.StartsWith('<') ||
            HasCustomAttribute(type.CustomAttributes, CompilerGeneratedAttributeFullName) ||
            HasCustomAttribute(type.CustomAttributes, ExcludeAttributeFullName))
        {
            return false;
        }

        // Skip delegate types (only runtime Invoke/BeginInvoke/EndInvoke methods).
        return !string.Equals(type.BaseType?.FullName, "System.MulticastDelegate", StringComparison.Ordinal);
    }

    private static bool ShouldInstrumentMethod(MethodDefinition method) =>
        method.HasBody &&
        !method.IsAbstract &&
        !method.IsPInvokeImpl &&
        !method.IsRuntime &&
        !method.IsSpecialName &&
        method.Body.Instructions.Count > 0 &&
        !method.Name.StartsWith('<') &&
        !HasCustomAttribute(method.CustomAttributes, CompilerGeneratedAttributeFullName) &&
        !HasCustomAttribute(method.CustomAttributes, ExcludeAttributeFullName);

    private static void WeaveMethod(
        MethodDefinition method,
        string typeName,
        MethodDefinition isEnabledGetter,
        MethodDefinition enterMethod)
    {
        MethodBody body = method.Body;
        body.SimplifyMacros();

        Instruction first = body.Instructions[0];
        ILProcessor il = body.GetILProcessor();

        il.InsertBefore(first, il.Create(OpCodes.Call, isEnabledGetter));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
        il.InsertBefore(first, il.Create(OpCodes.Ldstr, typeName));
        il.InsertBefore(first, il.Create(OpCodes.Ldstr, method.Name));
        il.InsertBefore(first, il.Create(OpCodes.Call, enterMethod));

        if (body.MaxStackSize < 2)
        {
            body.MaxStackSize = 2;
        }

        body.OptimizeMacros();
    }

    private static string FormatTypeName(TypeDefinition type)
    {
        string name = StripGenericArity(type.Name);
        return type.IsNested && type.DeclaringType is not null
            ? $"{FormatTypeName(type.DeclaringType)}.{name}"
            : name;
    }

    private static string StripGenericArity(string name)
    {
        int tickIndex = name.IndexOf('`', StringComparison.Ordinal);
        return tickIndex >= 0 ? name[..tickIndex] : name;
    }

    private static bool HasCustomAttribute(
        Mono.Collections.Generic.Collection<CustomAttribute> attributes,
        string fullName)
    {
        foreach (CustomAttribute attribute in attributes)
        {
            if (string.Equals(attribute.AttributeType.FullName, fullName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
