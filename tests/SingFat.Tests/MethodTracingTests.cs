using System.Collections.Concurrent;
using System.Text;
using SingFat.Device;
using SingFat.Diagnostics;
using SingFat.Files;
using SingFat.Volume;
using SingFat.Volume.Models;

namespace SingFat.Tests;

public sealed class MethodTracingTests : IDisposable
{
    public void Dispose()
    {
        if (FatVolume.IsMounted)
        {
            FatVolume.Unmount();
        }

        FatMethodTrace.Sink = null;
        FatTrace.Sink = null;
        FatTrace.MinimumLevel = FatTraceLevel.Debug;
    }

    [FactRequiringMethodTracing]
    public void AssemblyCarriesMethodTraceInstrumentedMarker()
    {
        object[] attributes = typeof(FatVolume).Assembly
            .GetCustomAttributes(typeof(MethodTraceInstrumentedAttribute), inherit: false);

        Assert.Single(attributes);
    }

    [Fact]
    public void MethodTraceIsDisabledByDefaultAndSilentWhenNull()
    {
        FatMethodTrace.Sink = null;
        Assert.False(FatMethodTrace.IsEnabled);

        using var device = new MemoryBlockDevice(2880, "method-trace-off");
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "QUIET", new FatFormatSettings(FatFormatType.Fat12, 2880)));
        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 2)));
        Assert.Equal(FatErrorCode.NoError, FatVolume.CreateDirectory("/silent"));
        FatVolume.Unmount();
    }

    [FactRequiringMethodTracing]
    public void MethodTraceCapturesPublicInternalPrivateVirtualNestedAndWorkerEntries()
    {
        var entries = new ConcurrentQueue<(string TypeName, string MethodName)>();
        FatTrace.Sink = null;
        FatMethodTrace.Sink = (typeName, methodName) => entries.Enqueue((typeName, methodName));

        Assert.True(FatMethodTrace.IsEnabled);

        using var device = new MemoryBlockDevice(2880, "method-trace-fat12");
        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "MTRACE", new FatFormatSettings(FatFormatType.Fat12, 2880)));

        Assert.Equal(
            FatContractErrorCode.NoError,
            FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 2, WriteQueueSize: 16)));

        Assert.Equal(FatErrorCode.NoError, FatVolume.CreateDirectory("/traced"));

        FatResult<FatFile> created = FatVolume.CreateAndOpenFile("/traced/hello.txt");
        Assert.True(created.IsSuccess);
        byte[] payload = Encoding.UTF8.GetBytes("Method tracing check!");
        Assert.True(created.Value!.Write(payload, 0, 0, payload.Length).IsSuccess);

        byte[] readBack = new byte[payload.Length];
        Assert.True(created.Value!.Read(readBack, 0, 0, readBack.Length).IsSuccess);
        created.Value!.Close();

        Assert.Equal(FatErrorCode.NoError, FatVolume.DeleteFile("/traced/hello.txt"));
        FatVolume.Unmount();

        (string TypeName, string MethodName)[] captured = [.. entries];

        // Public entry points
        Assert.Contains(("FatFormatter", "Format"), captured);
        Assert.Contains(("FatVolume", "Mount"), captured);
        Assert.Contains(("FatVolume", "CreateDirectory"), captured);
        Assert.Contains(("FatVolume", "CreateAndOpenFile"), captured);
        Assert.Contains(("FatFile", "Write"), captured);
        Assert.Contains(("FatFile", "Read"), captured);
        Assert.Contains(("FatVolume", "DeleteFile"), captured);
        Assert.Contains(("FatVolume", "Unmount"), captured);

        // Private / internal / nested / virtual / interface / background worker entries
        Assert.Contains(("FatVolume", "NormalizePath"), captured);
        Assert.Contains(("BlockCache", "GetCandidateNode"), captured);
        Assert.Contains(("BlockWriter", "WorkerMain"), captured);
        Assert.Contains(("BlockWriter", "WriteBatch"), captured);
        Assert.Contains(("MemoryBlockDevice", "ReadSectors"), captured);
        Assert.Contains(("MemoryBlockDevice", "WriteSectors"), captured);
        Assert.Contains(("Fat12", "AllocateChain"), captured);
        Assert.Contains(("Fat12.Fat12Internal", "InitializeBitmap"), captured);

        // Excluded trace classes, property accessors, constructors, and compiler-generated methods must not appear
        Assert.DoesNotContain(captured, e => string.Equals(e.TypeName, "FatTrace", StringComparison.Ordinal));
        Assert.DoesNotContain(captured, e => string.Equals(e.TypeName, "FatMethodTrace", StringComparison.Ordinal));
        Assert.DoesNotContain(captured, e => e.MethodName.StartsWith("get_", StringComparison.Ordinal));
        Assert.DoesNotContain(captured, e => e.MethodName.StartsWith("set_", StringComparison.Ordinal));
        Assert.DoesNotContain(captured, e => e.MethodName.StartsWith('.'));
        Assert.DoesNotContain(captured, e => e.MethodName.StartsWith('<'));
    }

    [FactRequiringMethodTracing]
    public void MethodTraceAndDiagnosticTraceAreIndependent()
    {
        var methodEntries = new ConcurrentQueue<(string TypeName, string MethodName)>();
        var traceMessages = new ConcurrentQueue<(FatTraceLevel Level, string Message)>();

        using var device = new MemoryBlockDevice(2880, "independent-trace");

        // 1) Method tracing only (FatTrace off)
        FatTrace.Sink = null;
        FatMethodTrace.Sink = (typeName, methodName) => methodEntries.Enqueue((typeName, methodName));

        Assert.Equal(
            FatContractErrorCode.NoError,
            FatFormatter.Format(device, "INDEP", new FatFormatSettings(FatFormatType.Fat12, 2880)));

        Assert.NotEmpty(methodEntries);
        Assert.Empty(traceMessages);
        Assert.False(FatTrace.IsEnabled(FatTraceLevel.Debug));

        // 2) Diagnostic tracing only (FatMethodTrace off)
        methodEntries.Clear();
        FatMethodTrace.Sink = null;
        FatTrace.MinimumLevel = FatTraceLevel.Info;
        FatTrace.Sink = (level, message) => traceMessages.Enqueue((level, message));

        Assert.Equal(FatContractErrorCode.NoError, FatVolume.Mount(device, new FatMountSettings(CacheMegabytes: 2)));
        FatVolume.Unmount();

        Assert.Empty(methodEntries);
        Assert.NotEmpty(traceMessages);
        Assert.False(FatMethodTrace.IsEnabled);
    }
}
