using System.Text.Json;
using Clocktail.Domain.Vf;
using Clocktail.Mcp;
using Clocktail.Tests.Domain;

namespace Clocktail.Tests.Mcp;

/// <summary>card_report's "daily profile kept but not on the card": built from card_settings as the reference card
/// answered it on the founders daily profile (2026-10-20), then with one setting at a time taken off it.</summary>
public class DailyOffCardTests
{
    private const string OnCard = """
        {"power":{"limit_w":600,"daily_w":600},
         "clock_offsets":{"core":{"offset_mhz":0},"memory":{"offset_mhz":358,"daily_mhz":358}},
         "vf_curve":{"points_off_daily":0},
         "rails":{"msvdd":{"offsets_mv":{"rel":0,"alt":0,"ov":0,"vmin":0},"daily_offsets_mv":{"rel":0,"alt":0,"ov":0,"vmin":0}}},
         "clock_domains":{"xbar":{"offset_mhz":300,"vdemand_mv":20,"daily_offset_mhz":300,"daily_vdemand_mv":20}},
         "fans":{"curves":[{"index":0,"curve":"50:20:1100,79:60:1995,86:100:2875","daily_curve":"50:20:1100,79:60:1995,86:100:2875"},
                           {"index":1,"curve":"50:20:1100,79:60:1995,86:100:2875","daily_curve":"50:20:1100,79:60:1995,86:100:2875"}]},
         "daily_profile":{"suspended":false,"keeps":["power/fe","fancurve/0","fancurve/1","pstates20/memory","rails/msvdd","vdemand/xbar","clockdomain/xbar","vf/core"]},
         "trial_in_force":false}
        """;

    private static List<string>? Off(string json) => SettingsTools.DailyOffCard(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void The_card_on_its_daily_profile_differs_in_nothing() => Assert.Empty(Off(OnCard)!);

    [Fact]
    public void An_explicit_curve_must_cover_the_same_points_and_takes_precedence_over_core_P0()
    {
        var vf = new FakeVf();
        var ctl = vf.Control();
        var curve = VfParser.Parse(vf.Info(), vf.Status(ctl), ctl);
        Assert.Equal(0, SettingsTools.PointsOffDaily(curve, "0*127", "240000"));
        Assert.Equal(1, SettingsTools.PointsOffDaily(curve, "0*126,15000", null));
        Assert.Null(SettingsTools.PointsOffDaily(curve, "0*126", null));
        Assert.Null(SettingsTools.PointsOffDaily(curve, "0*128", null));
        Assert.Null(SettingsTools.PointsOffDaily(curve, "invalid", null));
    }

    [Fact]
    public void A_matching_P0_core_value_cannot_hide_a_lost_effective_curve()
    {
        var vf = new FakeVf();
        var ctl = vf.Control();
        var curve = VfParser.Parse(vf.Info(), vf.Status(ctl), ctl);
        Assert.Equal(127, SettingsTools.PointsOffDaily(curve, null, "240000"));
        Assert.Equal(0, SettingsTools.PointsOffDaily(curve, null, "0"));
        Assert.Null(SettingsTools.PointsOffDaily(curve with { Mode = VfMode.Legacy }, null, "240000"));
        const string settings = """
            {"daily_profile":{"keeps":["pstates20/core"]},"vf_curve":{"points_off_daily":127},
             "clock_offsets":{"core":{"offset_mhz":240,"daily_mhz":240}}}
            """;
        Assert.Equal("V/F curve (127 points off it)", Assert.Single(Off(settings)!));
        Assert.Single(Off(settings.Replace("\"pstates20/core\"", "\"pstates20/core\",\"vf/core\""))!);
    }

    [Fact]
    public void Matching_requests_do_not_hide_a_stale_memory_clock_or_board_limit()
    {
        using var doc = JsonDocument.Parse("""
            {"power":{"limit_w":450,"daily_w":450,"firmware_w":575},
             "clock_offsets":{"memory":{"offset_mhz":3000,"daily_mhz":3000,"p0_mhz":18001,"stale_ceiling_mhz":15001}},
             "daily_profile":{"keeps":["power/fe","pstates20/memory"]}}
            """);
        var off = SettingsTools.DailyOffCard(doc.RootElement)!;
        Assert.Contains("firmware power limit 575 W (daily 450)", off);
        Assert.Contains("memory ceiling 15001 MHz (P0 18001)", off);
        var rows = SettingsTools.ReportRows(doc.RootElement, JsonSerializer.SerializeToElement(new { }));
        var memory = Assert.Single(rows, r => r.Name == "Memory offset");
        Assert.Equal(SettingsTools.Look, memory.Mark);
        Assert.Contains("15001 MHz", memory.Note);
        Assert.Equal(SettingsTools.Look, Assert.Single(rows, r => r.Name == "Daily profile").Mark);
    }

    [Fact]
    public void A_lower_cuda_ceiling_does_not_imply_a_lost_memory_offset()
    {
        Assert.Empty(Off("""
            {"clock_offsets":{"memory":{"offset_mhz":1758,"daily_mhz":1758,"p0_mhz":15759}},
             "perf_limits":[{"domain":"memory","ceiling_mhz":15559,"ceiling_by":"CUDA_MAX"}],
             "daily_profile":{"keeps":["pstates20/memory"]}}
            """)!);
    }

    [Fact]
    public void Daily_comparison_checks_raw_ratio_zero_rpm_band_and_clock_cap()
    {
        const string settings = """
            {"clock_ratio":{"raw":62259,"daily_raw":"62259"},
             "fans":{"curves":[{"index":1,"stop_start_c":"38:45","daily_stop_start_c":"38:45"}]},
             "clock_locks":[{"entry":0,"mode":2,"value":2500000}],
             "daily_profile":{"keeps":["clockratio/msvdd","fanstop/1","clocklimit/max"],"max_clock_mhz":2500}}
            """;
        Assert.Empty(Off(settings)!);
        var off = Off(settings.Replace("62259,", "62258,").Replace("38:45\",", "43:50\",")
            .Replace("{\"entry\":0,\"mode\":2,\"value\":2500000}", ""))!;
        Assert.Equal(3, off.Count);
        Assert.Contains(off, s => s.Contains("XBAR/core ratio"));
        Assert.Contains(off, s => s.Contains("43:50"));
        Assert.Contains(off, s => s.Contains("2500"));
    }

    [Fact]
    public void Missing_daily_readbacks_are_reported_as_unreadable()
    {
        var off = Off("""
            {"clock_locks":{"error":"no clock table"},
             "daily_profile":{"keeps":["clockratio/msvdd","fanstop/0","clocklimit/max"],"max_clock_mhz":2300}}
            """)!;
        Assert.Equal(3, off.Count);
        Assert.All(off, s => Assert.Contains("unreadable", s));
    }

    [Fact]
    public void A_card_back_at_stock_after_a_boot_lists_what_is_missing()
    {
        string stock = OnCard.Replace("\"limit_w\":600", "\"limit_w\":575").Replace("\"offset_mhz\":358", "\"offset_mhz\":0")
            .Replace("\"points_off_daily\":0", "\"points_off_daily\":70").Replace("\"offset_mhz\":300,\"vdemand_mv\":20", "\"offset_mhz\":0,\"vdemand_mv\":0")
            .Replace("\"offsets_mv\":{\"rel\":0", "\"offsets_mv\":{\"rel\":-50");
        var off = Off(stock)!;
        Assert.Contains("power limit 575 W (daily 600)", off);
        Assert.Contains("memory offset 0 MHz (daily +358)", off);
        Assert.Contains("V/F curve (70 points off it)", off);
        Assert.Contains("XBAR offset 0 MHz (daily +300)", off);
        Assert.Contains("XBAR voltage demand 0 mV (daily +20)", off);
        Assert.Contains("MSVDD REL offset -50 mV (daily 0)", off);
        Assert.Equal(6, off.Count);
    }

    [Fact]
    public void A_fan_curve_or_a_section_that_cannot_be_read_counts_too()
    {
        var off = Off(OnCard.Replace("\"curve\":\"50:20:1100,79:60:1995,86:100:2875\",\"daily_curve\"", "\"curve\":\"50:20:1100,83:50:1775,88:100:2875\",\"daily_curve\"")
                            .Replace("\"vf_curve\":{\"points_off_daily\":0}", "\"vf_curve\":{\"error\":\"unreadable\"}"))!;
        Assert.Equal(3, off.Count);   // both fan curves and the curve
        Assert.Contains("V/F curve unreadable", off);
        Assert.StartsWith("fan curve 0 (50 °C 20 % · 83 °C 50 %", off[0].Replace("fan curve 1", "fan curve 0"));
    }

    [Fact]
    public void Nothing_to_compare_while_suspended_in_a_trial_or_without_a_profile()
    {
        Assert.Null(Off(OnCard.Replace("\"suspended\":false", "\"suspended\":true")));
        Assert.Null(Off(OnCard.Replace("\"trial_in_force\":false", "\"trial_in_force\":true")));
        Assert.Null(Off("""{"power":{"limit_w":575},"trial_in_force":false}"""));
        Assert.Null(Off("""{"daily_profile":{"error":"the Clocktail service does not answer"}}"""));
    }
}
