using Common;
using NUnit.Framework;
using System.Collections.Generic;
using System.Linq;

namespace UnitTestCommon
{
    [TestFixture]
    public class LrcLibTests
    {
        [Test]
        public void Parse_ReadsStampsInAllPrecisions()
        {
            var lines = Lrc.Parse("[00:01.5] tenths\n[00:02.25] hundredths\r\n[01:03.125] millis\n[02:00] none");
            Assert.AreEqual(new long[] { 1500, 2250, 63125, 120000 }, lines.Select(l => l.TimeMs).ToArray());
            Assert.AreEqual("tenths", lines[0].Text);
        }

        [Test]
        public void Parse_RepeatsLinesWithSeveralStampsAndSortsThem()
        {
            var lines = Lrc.Parse("[00:30.00][00:10.00]Chorus\n[00:20.00]Verse");
            Assert.AreEqual(new[] { "Chorus", "Verse", "Chorus" }, lines.Select(l => l.Text).ToArray());
            Assert.AreEqual(new long[] { 10000, 20000, 30000 }, lines.Select(l => l.TimeMs).ToArray());
        }

        [Test]
        public void Parse_SkipsMetadataAndKeepsEmptyLines()
        {
            var lines = Lrc.Parse("[ar:Queen]\n[ti:Song]\n[00:01.00]One\n[00:05.00]\nno stamp here");
            Assert.AreEqual(2, lines.Count);
            Assert.AreEqual("", lines[1].Text);
        }

        [Test]
        public void Parse_AppliesOffsetAndStripsWordStamps()
        {
            var lines = Lrc.Parse("[offset:+500]\n[00:01.00]<00:01.00>Hello <00:01.50>world\n[00:00.20]Early");
            Assert.AreEqual(0, lines[0].TimeMs); // never negative
            Assert.AreEqual(500, lines[1].TimeMs);
            Assert.AreEqual("Hello world", lines[1].Text);
        }

        [Test]
        public void Parse_EmptyInput()
        {
            Assert.AreEqual(0, Lrc.Parse(null).Count);
            Assert.AreEqual(0, Lrc.Parse("").Count);
        }

        [Test]
        public void IndexAt_FindsTheLineBeingSung()
        {
            var lines = Lrc.Parse("[00:01.00]a\n[00:02.00]b\n[00:03.00]c");
            Assert.AreEqual(-1, Lrc.IndexAt(lines, 500));
            Assert.AreEqual(0, Lrc.IndexAt(lines, 1000));
            Assert.AreEqual(1, Lrc.IndexAt(lines, 2999));
            Assert.AreEqual(2, Lrc.IndexAt(lines, 100000));
            Assert.AreEqual(-1, Lrc.IndexAt(new List<LrcLine>(), 100));
        }

        [TestCase("Bohemian Rhapsody (Remastered 2011)", "Bohemian Rhapsody")]
        [TestCase("Bohemian Rhapsody - Remastered 2011", "Bohemian Rhapsody")]
        [TestCase("Under Pressure feat. David Bowie", "Under Pressure")]
        [TestCase("(Intro)", "(Intro)")]
        public void CleanTitle(string title, string expected)
        {
            Assert.AreEqual(expected, LrcLibMatch.CleanTitle(title));
        }

        [Test]
        public void Similarity_IgnoresCaseAccentsAndAmpersand()
        {
            Assert.AreEqual(1.0, LrcLibMatch.TitleSimilarity("Café del Mar", "cafe DEL mar"));
            Assert.AreEqual(1.0, LrcLibMatch.TitleSimilarity("Rock & Roll", "Rock and Roll"));
            Assert.GreaterOrEqual(LrcLibMatch.ArtistSimilarity("Queen", "Queen & David Bowie"), 0.8);
            Assert.Less(LrcLibMatch.TitleSimilarity("Yesterday", "Tomorrow"), 0.5);
        }

        static LrcLibTrack Track(long id, string title, string artist, double duration, bool synced = true, bool plain = true, string album = "Album") => new LrcLibTrack
        {
            Id = id,
            TrackName = title,
            ArtistName = artist,
            AlbumName = album,
            DurationSec = duration,
            SyncedLyrics = synced ? "[00:01.00]line" : null,
            PlainLyrics = plain ? "line" : null,
        };

        static readonly LyricsQuery Query = new LyricsQuery { Title = "Bohemian Rhapsody", Artist = "Queen", Album = "A Night at the Opera", DurationSec = 354.3 };

        [Test]
        public void Rank_PrefersSyncedLyricsOfTheSameLength()
        {
            var ranked = LrcLibMatch.Rank(new[]
            {
                Track(1, "Bohemian Rhapsody", "Queen", 362),                  // a live take, 8 s longer
                Track(2, "Bohemian Rhapsody", "Queen", 355, synced: false),   // right length, plain only
                Track(3, "Bohemian Rhapsody (Remastered 2011)", "Queen", 355),
                Track(4, "Bohemian Rhapsody", "Panic! at the Disco", 355),
            }, Query);
            Assert.AreEqual(new long[] { 3, 2, 1, 4 }, ranked.Select(t => t.Id).ToArray());
        }

        [Test]
        public void Rank_AlbumBreaksTies()
        {
            var ranked = LrcLibMatch.Rank(new[]
            {
                Track(1, "Bohemian Rhapsody", "Queen", 355, album: "Greatest Hits"),
                Track(2, "Bohemian Rhapsody", "Queen", 355, album: "A Night at the Opera"),
            }, Query);
            Assert.AreEqual(2, ranked[0].Id);
        }

        [Test]
        public void Best_RejectsOtherSongs()
        {
            var ranked = LrcLibMatch.Rank(new[] { Track(1, "Killer Queen", "Queen", 180), Track(2, "Bohemian Rhapsody", "Someone Else", 355) }, Query);
            Assert.IsNull(LrcLibMatch.Best(ranked, Query));
        }

        [Test]
        public void Best_SkipsEntriesWithoutLyrics()
        {
            var ranked = LrcLibMatch.Rank(new[] { Track(1, "Bohemian Rhapsody", "Queen", 355, synced: false, plain: false), Track(2, "Bohemian Rhapsody", "Queen", 400, synced: false) }, Query);
            Assert.AreEqual(2, LrcLibMatch.Best(ranked, Query)!.Id);
        }

        [Test]
        public void Best_WithUnknownArtistUsesTitleAndLength()
        {
            var query = new LyricsQuery { Title = "Bohemian Rhapsody", DurationSec = 355 };
            var ranked = LrcLibMatch.Rank(new[] { Track(1, "Bohemian Rhapsody", "Queen", 300), Track(2, "Bohemian Rhapsody", "Queen", 355) }, query);
            Assert.AreEqual(2, LrcLibMatch.Best(ranked, query)!.Id);
        }

        [Test]
        public void ParseResults_ReadsTheApiShapeAndRoundTrips()
        {
            const string json = "[{\"id\":7819208,\"name\":\"Bohemian Rhapsody\",\"trackName\":\"Bohemian Rhapsody\",\"artistName\":\"Queen\",\"albumName\":\"Queen's Greatest Hits\",\"duration\":355.0,\"instrumental\":false,\"plainLyrics\":\"Is this the real life?\",\"syncedLyrics\":\"[00:01.33] Is this the real life?\",\"hasWordSync\":false},"
                + "{\"id\":5,\"trackName\":\"Interlude\",\"artistName\":\"X\",\"albumName\":\"Y\",\"duration\":61,\"instrumental\":true,\"plainLyrics\":null,\"syncedLyrics\":null}]";
            var tracks = LrcLibClient.ParseResults(json);
            Assert.AreEqual(2, tracks.Count);
            Assert.AreEqual(7819208, tracks[0].Id);
            Assert.AreEqual(355.0, tracks[0].DurationSec);
            Assert.IsTrue(tracks[0].HasSynced);
            Assert.IsTrue(tracks[1].Instrumental);
            Assert.AreEqual(61, tracks[1].DurationSec);
            Assert.IsFalse(tracks[1].HasPlain);

            var copy = LrcLibTrack.FromJson(System.Text.Json.Nodes.JsonNode.Parse(tracks[0].ToJson().ToJsonString())!);
            Assert.AreEqual(tracks[0].SyncedLyrics, copy.SyncedLyrics);
            Assert.AreEqual(tracks[0].AlbumName, copy.AlbumName);
        }
    }
}
