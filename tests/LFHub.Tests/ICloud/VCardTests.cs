using LFHub.ICloud;
using LFHub.Tests.Fakes;

namespace LFHub.Tests.ICloud;

public class VCardTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];

    [Fact]
    public void LoopFollowsCard_IsItsOwn_AndReadsItsNameAndUid()
    {
        var card = FakeCardDav.LoopFollowCard("ABC-1", "LoopFollow - BG");
        Assert.True(VCard.IsOwnCard(card, "LoopFollow - BG"));
        Assert.True(VCard.IsNamed(card, "LoopFollow - BG"));
        Assert.False(VCard.IsNamed(card, "LoopFollow - B"));
        Assert.False(VCard.IsNamed(card, "loopfollow - bg"));
        Assert.Equal("ABC-1", VCard.Uid(card));
        Assert.Equal("2026-11-30T10:00:00Z", VCard.Rev(card));
    }

    [Theory]
    [InlineData("TEL;TYPE=CELL:+46700000000")]
    [InlineData("EMAIL:someone@example.org")]
    [InlineData("NOTE:keep me")]
    [InlineData("item1.X-ABLabel:Mum")]
    [InlineData("item1.URL:https://example.org")]
    [InlineData("ADR:;;Street 1;;;;")]
    [InlineData("X-SOCIALPROFILE:x")]
    public void ACardWithAnythingElse_IsSomeonesContact(string line)
    {
        var card = FakeCardDav.LoopFollowCard("ABC-1", "LoopFollow - BG").Replace("END:VCARD", line + "\r\nEND:VCARD");
        Assert.False(VCard.IsOwnCard(card, "LoopFollow - BG"));
    }

    [Theory]
    [InlineData("N:;LoopFollow - BG;;;\r\nFN:LoopFollow - BG", "LoopFollow - BG", true)]
    [InlineData("N:;LoopFollow - BG;;;", "LoopFollow - BG", false)]
    [InlineData("FN:LoopFollow - BG", "LoopFollow - BG", true)]
    [InlineData("N:;Kid\\, 2 - BG;;;\r\nFN:Kid\\, 2 - BG", "Kid, 2 - BG", true)]
    [InlineData("N:Smith;LoopFollow - BG;;;\r\nFN:LoopFollow - BG", "LoopFollow - BG", false)]
    [InlineData("N:;LoopFollow - BG;Anna;;\r\nFN:LoopFollow - BG", "LoopFollow - BG", false)]
    [InlineData("N:;LoopFollow - BG;;;Jr.\r\nFN:LoopFollow - BG", "LoopFollow - BG", false)]
    [InlineData("N:;LoopFollow - BG;;;\r\nFN:Anna LoopFollow - BG", "LoopFollow - BG", false)]
    [InlineData("N:LoopFollow - BG;;;;\r\nFN:Other", "LoopFollow - BG", false)]
    [InlineData("N:Smith;Anna;;;\r\nFN:LoopFollow - BG", "LoopFollow - BG", false)]
    public void Names_MustBeExactlyLoopFollowsNameAndNothingElse(string lines, string name, bool named) =>
        Assert.Equal(named, VCard.IsNamed($"BEGIN:VCARD\r\n{lines}\r\nEND:VCARD\r\n", name));

    [Fact]
    public void Folding_KeepsCharactersWhole_AndLinesWithin75Octets()
    {
        var name = string.Concat(Enumerable.Repeat("😀é", 40)) + " - BG";
        var card = VCard.New("lfhub-1", name, Png);
        foreach (var line in card.Split("\r\n"))
        {
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(line) <= 75);
            Assert.DoesNotContain(line.EnumerateRunes(), r => r == System.Text.Rune.ReplacementChar);
        }
        Assert.Equal(name, VCard.FullName(card));
        Assert.True(VCard.IsOwnCard(card, name));
    }

    [Fact]
    public void WithPhoto_SwapsThePhotoAndItsDerivedFields_KeepingEverythingElse()
    {
        var card = FakeCardDav.LoopFollowCard("ABC-1", "LoopFollow - BG")
            .Replace("END:VCARD", "X-UNKNOWN;P=1:kept\r\nTEL:+46700000000\r\nEND:VCARD");
        var updated = VCard.WithPhoto(card, Png);
        var lines = VCard.Unfold(updated);
        Assert.Equal(["BEGIN", "VERSION", "PRODID", "N", "FN", "UID", "REV", "X-UNKNOWN", "TEL", "PHOTO", "END"],
            lines.Select(VCard.Name));
        Assert.Equal("PHOTO;ENCODING=b;TYPE=PNG:" + Convert.ToBase64String(Png), lines[^2]);
        Assert.DoesNotContain(lines, l => l.StartsWith("X-IMAGE", StringComparison.Ordinal) || l.Contains("ABCROP", StringComparison.Ordinal));
        Assert.Contains("X-UNKNOWN;P=1:kept", lines);
    }

    [Fact]
    public void Lines_AreFoldedAt75_AndUnfoldBack()
    {
        var png = new byte[3000];
        Random.Shared.NextBytes(png);
        var card = VCard.New("lfhub-1", "LoopFollow - BG", png);
        Assert.All(card.Split("\r\n"), l => Assert.True(l.Length <= 75));
        Assert.Equal("PHOTO;ENCODING=b;TYPE=PNG:" + Convert.ToBase64String(png), VCard.Unfold(card).Single(l => l.StartsWith("PHOTO", StringComparison.Ordinal)));
        Assert.True(VCard.IsOwnCard(card, "LoopFollow - BG"));
        Assert.Equal("lfhub-1", VCard.Uid(card));
        Assert.Equal("LoopFollow - BG", VCard.GivenName(card));
    }

    [Fact]
    public void New_EscapesTheName()
    {
        var card = VCard.New("lfhub-1", "Kid; 2, x - BG", Png);
        Assert.Contains("N:;Kid\\; 2\\, x - BG;;;", card);
        Assert.True(VCard.IsNamed(card, "Kid; 2, x - BG"));
    }

    [Fact]
    public void WithPhoto_OfSomethingThatIsNotACard_Throws() =>
        Assert.Throws<FormatException>(() => VCard.WithPhoto("hello", Png));
}
