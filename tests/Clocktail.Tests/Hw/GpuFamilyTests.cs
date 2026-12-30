using Clocktail.Hw;

namespace Clocktail.Tests.Hw;

public class GpuFamilyTests
{
    [Theory]
    [InlineData(12, 0, GpuFamily.Blackwell)]
    [InlineData(8, 9, GpuFamily.Ada)]
    public void Supported_compute_capabilities_name_their_family(int major, int minor, GpuFamily family) =>
        Assert.Equal(family, GpuFamilies.FromComputeCapability(major, minor));

    [Theory]
    [InlineData(8, 6)]   // RTX 30 (Ampere)
    [InlineData(8, 0)]   // A100
    [InlineData(9, 0)]   // H100
    [InlineData(10, 0)]  // B200
    [InlineData(12, 1)]
    [InlineData(7, 5)]   // RTX 20 (Turing)
    public void Other_architectures_are_not_targets(int major, int minor) =>
        Assert.Null(GpuFamilies.FromComputeCapability(major, minor));

    [Fact]
    public void Series_names_the_family_as_the_person_knows_it()
    {
        Assert.Equal("RTX 50", GpuFamilies.Series(GpuFamily.Blackwell));
        Assert.Equal("RTX 40", GpuFamilies.Series(GpuFamily.Ada));
    }

    private static GpuTarget Target(uint deviceId, int major, int minor) =>
        new("0000:0a:00.0", "card", deviceId, 0x889c1043, major, minor, @"PCI\VEN_10DE&DEV_2684&SUBSYS_889C1043\ONE", 1, 1);

    [Fact]
    public void An_ada_target_validates_and_reports_its_family_but_is_not_the_validated_reference()
    {
        var t = Target(0x268410de, 8, 9);
        t.Validate();
        Assert.Equal(GpuFamily.Ada, t.Family);
        Assert.False(t.Validated);
    }

    [Theory]
    [InlineData(8, 6)]
    [InlineData(9, 0)]
    public void An_unsupported_architecture_is_refused(int major, int minor)
    {
        var t = Target(0x220410de, major, minor);
        Assert.Null(t.Family);
        Assert.Throws<NotSupportedException>(t.Validate);
    }

    [Fact]
    public void A_supported_family_still_needs_an_nvidia_device_and_a_full_pci_address()
    {
        Assert.Throws<NotSupportedException>(Target(0x26841002, 8, 9).Validate);
        Assert.Throws<NotSupportedException>(new GpuTarget("0a:00.0", "card", 0x268410de, 0, 8, 9, "PnP", 1, 1).Validate);
    }
}
