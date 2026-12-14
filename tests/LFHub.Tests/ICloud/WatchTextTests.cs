using System.IO.Compression;
using System.Text.Json.Nodes;
using LFHub.Engine.State;
using LFHub.ICloud;

namespace LFHub.Tests.ICloud;

public class WatchTextTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 18, 2, 0, DateTimeKind.Utc);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(12);

    private static readonly JsonObject AllNames = new()
    {
        ["BG"] = "LoopFollow - BG",
        ["Trend"] = "LoopFollow - Trend",
        ["Delta"] = "LoopFollow - Delta",
        ["IOB"] = "LoopFollow - IOB",
    };

    private static ClientSettings Settings(JsonObject? extra = null)
    {
        var json = new JsonObject { ["contactNames"] = AllNames.DeepClone(), ["timeZone"] = "Europe/Stockholm" };
        foreach (var (k, v) in extra ?? []) json[k] = v?.DeepClone();
        return ClientSettings.FromJson(json);
    }

    private static IReadOnlyList<ContactCard> Cards(ClientSettings settings, WatchReading? reading = null, DateTime? now = null) =>
        WatchText.Cards(reading ?? new WatchReading(Now.AddMinutes(-2), 120, 5, "Flat", 1.23), settings, settings.Contact,
            now ?? Now, StaleAfter);

    [Fact]
    public void ByDefault_OnlyTheBgCardIsWritten_WithTheValueAndTheTime()
    {
        var card = Assert.Single(Cards(Settings()));
        Assert.Equal("BG", card.Type);
        Assert.Equal("LoopFollow - BG", card.Name);
        Assert.Equal("120", card.Frame.Primary);
        Assert.Empty(card.Frame.Extras);
        Assert.Equal("19:00", card.Frame.Time);
        Assert.False(card.Frame.Stale);
        Assert.Equal(0x000000u, card.Frame.Background);
        Assert.Equal(0xFFFFFFu, card.Frame.PrimaryColor);
    }

    [Fact]
    public void TwelveHourTime_HasAPlainSpaceBeforeAmPm()
    {
        var card = Assert.Single(Cards(Settings(new JsonObject { ["timeFormat"] = "h:mm\u202Fa" })));
        Assert.Equal("7:00 PM", card.Frame.Time);
    }

    [Fact]
    public void Separate_GivesEachTypeItsOwnCard_InLoopFollowsOrder()
    {
        var cards = Cards(Settings(new JsonObject { ["contactTrend"] = "Separate", ["contactDelta"] = "Separate", ["contactIOB"] = "Separate" }));
        Assert.Equal(["BG", "Trend", "Delta", "IOB"], cards.Select(c => c.Type));
        Assert.Equal(["120", "→", "+5", "1.2"], cards.Select(c => c.Frame.Primary));
    }

    [Fact]
    public void Include_AddsTheValuesBelowTheTarget_TrendDeltaIobInOrder()
    {
        var cards = Cards(Settings(new JsonObject
        {
            ["contactTrend"] = "Include",
            ["contactDelta"] = "Include",
            ["contactIOB"] = "Include",
        }));
        var bg = Assert.Single(cards);
        Assert.Equal(["→", "+5", "1.2"], bg.Frame.Extras);
    }

    [Fact]
    public void Include_IntoASeparateCard_FollowsItsTarget()
    {
        var cards = Cards(Settings(new JsonObject
        {
            ["contactDelta"] = "Separate",
            ["contactIOB"] = "Include",
            ["contactIOBTarget"] = "Delta",
            ["contactTrend"] = "Include",
            ["contactTrendTarget"] = "IOB",
        }));
        Assert.Equal(["BG", "Delta"], cards.Select(c => c.Type));
        Assert.Empty(cards[0].Frame.Extras);
        Assert.Equal(["1.2"], cards[1].Frame.Extras);
    }

    [Fact]
    public void Mmol_UsesOneDecimalAndThePhonesSeparator()
    {
        var cards = Cards(Settings(new JsonObject
        {
            ["units"] = "mmol/L",
            ["decimalSeparator"] = ",",
            ["contactDelta"] = "Include",
        }),
            new WatchReading(Now, 120, -3, "FortyFiveDown", 12.6));
        Assert.Equal("6,7", cards[0].Frame.Primary);
        Assert.Equal(["-0,2"], cards[0].Frame.Extras);
    }

    [Theory]
    [InlineData(39, "LOW")]
    [InlineData(40, "40")]
    [InlineData(399, "399")]
    [InlineData(400, "HIGH")]
    public void TheMetersRange_ShowsLowAndHigh(int sgv, string shown) =>
        Assert.Equal(shown, Cards(Settings(), new WatchReading(Now, sgv, 0, "Flat", null))[0].Frame.Primary);

    [Theory]
    [InlineData("FortyFiveDown", "↘")]
    [InlineData("DoubleUp", "↑↑")]
    [InlineData("DoubleDown", "↓↓")]
    [InlineData("NONE", "-")]
    [InlineData(null, "")]
    public void Arrows_AreDrawnWithoutVariationSelectors(string? direction, string arrow) =>
        Assert.Equal(arrow, WatchText.Arrow(direction));

    [Theory]
    [InlineData(1.23, "1.2")]
    [InlineData(12.6, "13")]
    [InlineData(0, "0")]
    public void Iob_FollowsInsulinMetric(double iob, string shown) =>
        Assert.Equal(shown, WatchText.Iob(iob, ClientSettings.Default));

    [Theory]
    [InlineData(180, ContactSettings.DynamicYellow)]
    [InlineData(179, ContactSettings.DynamicGreen)]
    [InlineData(71, ContactSettings.DynamicGreen)]
    [InlineData(70, ContactSettings.DynamicRed)]
    public void Dynamic_ColoursTheBgCardOnly(int sgv, uint color)
    {
        var cards = Cards(Settings(new JsonObject { ["contactColorMode"] = "Dynamic", ["contactTrend"] = "Separate" }),
            new WatchReading(Now, sgv, 0, "Flat", null));
        Assert.Equal(color, cards[0].Frame.PrimaryColor);
        Assert.Equal(0xFFFFFFu, cards[1].Frame.PrimaryColor);
    }

    [Fact]
    public void Colours_FollowTheSettings_UnknownOnesTakeTheDefaults()
    {
        var card = Cards(Settings(new JsonObject { ["contactBackgroundColor"] = "purple", ["contactTextColor"] = "pink" }))[0];
        Assert.Equal(0x800080u, card.Frame.Background);
        Assert.Equal(0xFFFFFFu, card.Frame.TextColor);
    }

    [Fact]
    public void Stale_EveryCardShowsNoValueButKeepsTheTime()
    {
        var settings = Settings(new JsonObject { ["contactTrend"] = "Separate", ["contactIOB"] = "Include" });
        var reading = new WatchReading(Now - StaleAfter, 250, 30, "DoubleUp", 3);
        var cards = Cards(settings, reading);
        Assert.All(cards, c =>
        {
            Assert.True(c.Frame.Stale);
            Assert.Equal("", c.Frame.Primary);
            Assert.Empty(c.Frame.Extras);
            Assert.Equal("18:50", c.Frame.Time);
        });
        Assert.False(Cards(settings, reading, Now.AddSeconds(-1))[0].Frame.Stale);
    }

    [Theory]
    [InlineData("\u066B")]
    [InlineData("\u00B7")]
    [InlineData("")]
    [InlineData(";")]
    public void ASeparatorOtherThanADotOrAComma_IsADot(string separator)
    {
        var cards = Cards(Settings(new JsonObject
        {
            ["units"] = "mmol/L",
            ["decimalSeparator"] = separator,
            ["contactDelta"] = "Include",
            ["contactIOB"] = "Include",
        }),
            new WatchReading(Now, 101, -3, "Flat", 1.4));
        Assert.Equal("5.6", cards[0].Frame.Primary);
        Assert.Equal(["-0.2", "1.4"], cards[0].Frame.Extras);
    }

    [Fact]
    public void TheTime_FollowsThePhonesFormat()
    {
        var card = Cards(Settings(new JsonObject { ["timeFormat"] = "h:mm a" }))[0];
        Assert.Equal("7:00 PM", card.Frame.Time);
    }

    [Fact]
    public void Fingerprint_ChangesWithWhatTheImageShows_AndOnlyThen()
    {
        var a = Cards(Settings())[0];
        var b = Cards(Settings())[0];
        Assert.Equal(a.Fingerprint, b.Fingerprint);
        Assert.NotEqual(a.Fingerprint, Cards(Settings(), new WatchReading(Now.AddMinutes(-2), 121, 6, "Flat", 1.23))[0].Fingerprint);
        Assert.NotEqual(a.Fingerprint, Cards(Settings(new JsonObject { ["contactTextColor"] = "red" }))[0].Fingerprint);
        // IOB alone is not on the BG card.
        Assert.Equal(a.Fingerprint, Cards(Settings(), new WatchReading(Now.AddMinutes(-2), 120, 5, "Flat", 4))[0].Fingerprint);
    }

    [Theory]
    [InlineData("BG", "LoopFollow - BG", true)]
    [InlineData("BG", "LF Kid 2 - BG", true)]
    [InlineData("IOB", "LoopFollow - IOB", true)]
    [InlineData("BG", "LoopFollow - Trend", false)]
    [InlineData("BG", "Mum", false)]
    [InlineData("BG", " - BG", false)]
    [InlineData("BG", "  - BG", false)]
    [InlineData("BG", "LoopFollow - bg", false)]
    [InlineData("BG", "LoopFollow - BG ", false)]
    [InlineData("BG", "Loop\nFollow - BG", false)]
    public void Names_MustEndInTheirOwnType(string type, string name, bool accepted) =>
        Assert.Equal(accepted, ContactSettings.IsCardName(name, type));

    [Fact]
    public void Names_ThatDoNotFit_AreLeftOut_SoNoCardIsWritten()
    {
        var settings = ClientSettings.FromJson(new JsonObject
        {
            ["contactNames"] = new JsonObject { ["BG"] = "Mum", ["Trend"] = "LoopFollow - Trend" },
            ["contactTrend"] = "Separate",
        });
        Assert.Equal(["Trend"], settings.Contact.Names.Keys);
        Assert.Equal(["Trend"], Cards(settings).Select(c => c.Type));
        Assert.Empty(Cards(ClientSettings.FromJson(new JsonObject())));
        Assert.Empty(Cards(ClientSettings.FromJson(new JsonObject { ["contactNames"] = "LoopFollow - BG" })));
    }

    [Fact]
    public void TheFont_HasEveryCharacterTheTextsUse()
    {
        var renderer = ContactImageRenderer.Shared;
        var texts = new List<string> { "LOW", "HIGH", "AM", "PM", "am", "pm", "0123456789", ".,+-:", "-", "–" };
        // Every separator the settings let through.
        foreach (var separator in new[] { ".", ",", "\u066B", "\u2396", "" })
            texts.Add(Cards(Settings(new JsonObject
            {
                ["units"] = "mmol/L",
                ["decimalSeparator"] = separator,
                ["contactDelta"] = "Include",
                ["contactIOB"] = "Include",
            }), new WatchReading(Now, 101, -3, "Flat", 1.25))[0].Frame switch
            { var f => f.Primary + string.Concat(f.Extras) });
        foreach (var d in new[] { "Flat", "DoubleUp", "SingleUp", "FortyFiveUp", "FortyFiveDown", "SingleDown", "DoubleDown", "NONE" })
            texts.Add(WatchText.Arrow(d));
        foreach (var c in string.Concat(texts).Where(c => c != ' '))
            Assert.True(renderer.HasGlyph(c), $"no glyph for U+{(int)c:X4}");
    }

    [Fact]
    public void Png_IsA300PixelRgbImage()
    {
        var png = ContactImageRenderer.Shared.Png(Cards(Settings())[0].Frame);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], png[..8]);
        var pixels = Pixels(png);
        Assert.Equal(300 * (1 + 300 * 3), pixels.Length);
    }

    [Fact]
    public void Png_DrawsTheValueInTheTextColour()
    {
        var frame = new ContactFrame("120", [], 0x000000, 0x00FF00, 0xFFFFFF, "19:00", false);
        var pixels = Pixels(ContactImageRenderer.Shared.Png(frame));
        Assert.Contains(Rgb(pixels), p => p == (0, 255, 0));
        Assert.Contains(Rgb(pixels), p => p == (255, 255, 255));
    }

    [Fact]
    public void Stale_ImagesShowNothingOfTheValue()
    {
        var a = ContactImageRenderer.Shared.Png(new ContactFrame("", [], 0, 0, 0, "18:50", true));
        var b = ContactImageRenderer.Shared.Png(new ContactFrame("250", ["↑↑"], 0xFF0000, 0x00FF00, 0xFFFFFF, "18:50", true));
        Assert.Equal(a, b);
        Assert.DoesNotContain(Rgb(Pixels(b)), p => p == (255, 0, 0) || p == (0, 255, 0));
    }

    [Fact]
    public void Png_FitsLongTexts_AndSkipsCharactersOfTheTimeTheFontLacks()
    {
        var frame = new ContactFrame("HIGH", ["↑↑", "+12,5", "10.5"], 0, 0xFFFFFF, 0xFFFFFF, "下午7:00 PM", false);
        var pixels = Pixels(ContactImageRenderer.Shared.Png(frame));
        Assert.Equal(300 * (1 + 300 * 3), pixels.Length);
    }

    [Theory]
    [InlineData("5\u066B6", new string[0])]
    [InlineData("120", new[] { "+0\u066B2" })]
    [InlineData("\u0661\u0662\u0660", new string[0])]
    public void AValueWithACharacterTheFontLacks_IsDrawnAsTheStaleImage(string primary, string[] extras)
    {
        var frame = new ContactFrame(primary, extras, 0, 0xFFFFFF, 0xFFFFFF, "19:00", false);
        var stale = new ContactFrame("", [], 0, 0, 0, "19:00", true);
        Assert.Equal(ContactImageRenderer.Shared.Png(stale), ContactImageRenderer.Shared.Png(frame));
    }

    [Theory]
    [InlineData("10:00 PM")]
    [InlineData("12:59 AM")]
    [InlineData("23:59")]
    public void TheTime_StaysInsideTheCircleAWatchCropsTo(string time)
    {
        foreach (var stale in new[] { false, true })
        {
            var frame = new ContactFrame(stale ? "" : "120", [], 0, 0xFFFFFF, 0xFFFFFF, time, stale);
            var pixels = Pixels(ContactImageRenderer.Shared.Png(frame));
            var inked = 0;
            for (var y = 0; y < 300; y++)
                for (var x = 0; x < 300; x++)
                {
                    var i = y * (1 + 300 * 3) + 1 + x * 3;
                    if (pixels[i] == 0 && pixels[i + 1] == 0 && pixels[i + 2] == 0) continue;
                    var dx = x + 0.5 - 150;
                    var dy = y + 0.5 - 150;
                    if (y > 232) inked++;
                    Assert.True(dx * dx + dy * dy <= 150 * 150, $"ink at ({x},{y}) lies outside the circle");
                }
            Assert.True(inked > 0, "the time is drawn");
        }
    }

    [Fact]
    public async Task Png_CanBeDrawnFromSeveralThreads()
    {
        var frame = Cards(Settings())[0].Frame;
        var expected = ContactImageRenderer.Shared.Png(frame);
        var all = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => ContactImageRenderer.Shared.Png(frame))));
        Assert.All(all, png => Assert.Equal(expected, png));
    }

    /// <summary>
    /// Writes sample images to the folder named by LFHUB_CONTACT_SAMPLES, for a look by eye;
    /// does nothing without it.
    /// </summary>
    [Fact]
    public void Samples_AreWrittenWhenAsked()
    {
        if (Environment.GetEnvironmentVariable("LFHUB_CONTACT_SAMPLES") is not { Length: > 0 } folder) return;
        Directory.CreateDirectory(folder);
        var samples = new Dictionary<string, ContactFrame>
        {
            ["bg-mgdl"] = new("120", [], 0x000000, 0xFFFFFF, 0xFFFFFF, "19:00", false),
            ["bg-mmol-dynamic"] = new("6,7", [], 0x000000, ContactSettings.DynamicGreen, 0xFFFFFF, "19:00", false),
            ["bg-low"] = new("LOW", [], 0x000000, ContactSettings.DynamicRed, 0xFFFFFF, "19:00", false),
            ["bg-high-12h"] = new("HIGH", [], 0x000000, ContactSettings.DynamicYellow, 0xFFFFFF, "7:00 PM", false),
            ["bg-one-extra"] = new("142", ["↗"], 0x0000FF, 0xFFFFFF, 0xFFFFFF, "19:00", false),
            ["bg-three-extras"] = new("11,4", ["↑↑", "+0,6", "2,4"], 0x000000, 0xFFFFFF, 0xFFFFFF, "19:00", false),
            ["trend"] = new("↓↓", [], 0x000000, 0xFFFFFF, 0xFFFFFF, "19:00", false),
            ["delta"] = new("-12", [], 0x000000, 0xFFFFFF, 0xFFFFFF, "19:00", false),
            ["iob"] = new("10", [], 0x000000, 0xFFFFFF, 0xFFFFFF, "19:00", false),
            ["stale"] = new("", [], 0, 0, 0, "18:50", true),
            ["white-on-orange"] = new("98", ["→", "+2"], 0xFF8000, 0xFFFFFF, 0xFFFFFF, "19:00", false),
        };
        foreach (var (name, frame) in samples)
            File.WriteAllBytes(Path.Combine(folder, name + ".png"), ContactImageRenderer.Shared.Png(frame));
    }

    /// The image's filtered scanlines, inflated.
    private static byte[] Pixels(byte[] png)
    {
        using var idat = new MemoryStream();
        for (var i = 8; i < png.Length;)
        {
            var length = (png[i] << 24) | (png[i + 1] << 16) | (png[i + 2] << 8) | png[i + 3];
            var type = System.Text.Encoding.ASCII.GetString(png, i + 4, 4);
            if (type == "IHDR")
            {
                Assert.Equal(300, (png[i + 8] << 24) | (png[i + 9] << 16) | (png[i + 10] << 8) | png[i + 11]);
                Assert.Equal(2, png[i + 17]);
            }
            if (type == "IDAT") idat.Write(png, i + 8, length);
            i += 12 + length;
        }
        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        z.CopyTo(raw);
        return raw.ToArray();
    }

    private static IEnumerable<(int, int, int)> Rgb(byte[] scanlines)
    {
        for (var y = 0; y < 300; y++)
            for (var x = 0; x < 300; x++)
            {
                var i = y * 901 + 1 + x * 3;
                yield return (scanlines[i], scanlines[i + 1], scanlines[i + 2]);
            }
    }
}
