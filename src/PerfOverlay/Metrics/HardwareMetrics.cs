namespace PerfOverlay.Metrics;

public enum GpuAdapterKind { Integrated, External, Discrete }

public sealed record GpuAdapterMetrics(string Name, GpuAdapterKind Kind, double? UtilizationPercent, double? VramPercent);

public readonly record struct HardwareMetrics(double? CpuUtilizationPercent, double? MemoryUtilizationPercent, IReadOnlyList<GpuAdapterMetrics> Gpus);
