namespace Clocktail.Hw;

/// <summary>
/// The GPU families the hardware path identifies, by CUDA compute capability. Which controls a card has, and the layout of
/// every structure, are still discovered on the card and checked on every write; a family only says which architectures may
/// be selected as the target at all.
/// </summary>
public enum GpuFamily
{
    /// <summary>GeForce RTX 50, compute capability 12.0: the reference family.</summary>
    Blackwell,
    /// <summary>GeForce RTX 40, compute capability 8.9 (read live on an RTX 4090, driver 621.40).</summary>
    Ada,
}

public static class GpuFamilies
{
    /// <summary>The family of a compute capability, or null when it is not a target.</summary>
    public static GpuFamily? FromComputeCapability(int major, int minor) => (major, minor) switch
    {
        (12, 0) => GpuFamily.Blackwell,
        (8, 9) => GpuFamily.Ada,
        _ => null,
    };

    /// <summary>The series name the person knows the family by.</summary>
    public static string Series(GpuFamily family) => family switch
    {
        GpuFamily.Blackwell => "RTX 50",
        GpuFamily.Ada => "RTX 40",
        _ => family.ToString(),
    };
}
