/*
 * Copyright (c) 2026 Macho Vidal
 *
 * This file is part of MusicBay
 *
 * MusicBay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * MusicBay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with MusicBay. If not, see <http://www.gnu.org/licenses/>.
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Common
{
    public class LrcLine
    {
        public long TimeMs;
        public string Text = "";
    }

    /// <summary>Parses LRC: "[mm:ss.xx] text" lines, several stamps per line, and the [offset:] tag.</summary>
    public static class Lrc
    {
        static readonly Regex Stamp = new Regex(@"\G\s*\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]");
        static readonly Regex OffsetTag = new Regex(@"^\s*\[offset:\s*([+-]?\d+)\s*\]", RegexOptions.IgnoreCase);
        static readonly Regex WordStamp = new Regex(@"<\d{1,3}:\d{1,2}(?:[.:]\d{1,3})?>"); // enhanced LRC, highlighted per line here

        public static List<LrcLine> Parse(string? text)
        {
            var lines = new List<LrcLine>();
            if (string.IsNullOrEmpty(text)) { return lines; }
            long offset = 0;
            foreach (var raw in text!.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                var offsetMatch = OffsetTag.Match(line);
                if (offsetMatch.Success) { offset = long.Parse(offsetMatch.Groups[1].Value, CultureInfo.InvariantCulture); continue; }

                var stamps = new List<long>();
                int pos = 0;
                for (var m = Stamp.Match(line); m.Success; m = Stamp.Match(line, pos))
                {
                    stamps.Add(ToMs(m));
                    pos = m.Index + m.Length;
                }
                if (stamps.Count == 0) { continue; } // metadata such as [ar:] or stray text

                string words = WordStamp.Replace(line.Substring(pos), "").Trim();
                // a positive offset shows the lyrics sooner
                lines.AddRange(stamps.Select(ms => new LrcLine { TimeMs = Math.Max(0, ms - offset), Text = words }));
            }
            return lines.OrderBy(l => l.TimeMs).ToList(); // stable, so lines sharing a stamp keep their order
        }

        static long ToMs(Match m)
        {
            long minutes = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            long seconds = long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            string fraction = m.Groups[3].Success ? m.Groups[3].Value : "0";
            long ms = long.Parse(fraction.PadRight(3, '0'), CultureInfo.InvariantCulture); // ".5" tenths, ".50" hundredths, ".500" ms
            return (minutes * 60 + seconds) * 1000 + ms;
        }

        /// <summary>The line being sung at this position: the last one already started, or -1 before the first.</summary>
        public static int IndexAt(IReadOnlyList<LrcLine> lines, long positionMs)
        {
            int low = 0, high = lines.Count - 1, found = -1;
            while (low <= high)
            {
                int middle = (low + high) / 2;
                if (lines[middle].TimeMs <= positionMs) { found = middle; low = middle + 1; } else { high = middle - 1; }
            }
            return found;
        }
    }

    /// <summary>One lyrics entry from LRCLIB. The same JSON shape is used to keep it on the phone.</summary>
    public class LrcLibTrack
    {
        public long Id;
        public string TrackName = "";
        public string ArtistName = "";
        public string AlbumName = "";
        public double DurationSec;
        public bool Instrumental;
        public string? PlainLyrics;
        public string? SyncedLyrics;

        public bool HasSynced => !string.IsNullOrWhiteSpace(SyncedLyrics);
        public bool HasPlain => !string.IsNullOrWhiteSpace(PlainLyrics);

        public static LrcLibTrack FromJson(JsonNode node) => new LrcLibTrack
        {
            Id = node["id"]?.GetValue<long>() ?? 0,
            TrackName = node["trackName"]?.GetValue<string>() ?? "",
            ArtistName = node["artistName"]?.GetValue<string>() ?? "",
            AlbumName = node["albumName"]?.GetValue<string>() ?? "",
            DurationSec = node["duration"]?.GetValue<double>() ?? 0,
            Instrumental = node["instrumental"]?.GetValue<bool>() ?? false,
            PlainLyrics = node["plainLyrics"]?.GetValue<string>(),
            SyncedLyrics = node["syncedLyrics"]?.GetValue<string>(),
        };

        public JsonObject ToJson() => new JsonObject
        {
            ["id"] = Id,
            ["trackName"] = TrackName,
            ["artistName"] = ArtistName,
            ["albumName"] = AlbumName,
            ["duration"] = DurationSec,
            ["instrumental"] = Instrumental,
            ["plainLyrics"] = PlainLyrics,
            ["syncedLyrics"] = SyncedLyrics,
        };
    }

    /// <summary>What is known about the song playing; Artist and Album are null when its tags lack them.</summary>
    public class LyricsQuery
    {
        public string Title = "";
        public string? Artist;
        public string? Album;
        public double DurationSec;
    }

    /// <summary>Orders LRCLIB results by how well they fit the song. LRCLIB often has the same song from many albums.</summary>
    public static class LrcLibMatch
    {
        const double MinTitleSimilarity = 0.5;
        const double MinArtistSimilarity = 0.3;
        const double DurationExactSec = 2; // LRCLIB's own matching tolerance
        const double DurationGiveUpSec = 10; // past this, synced lines are too far off to beat plain lyrics of the right length
        const double DurationWrongSec = 20; // another edit or a live take: synced lines would drift

        static readonly Regex Brackets = new Regex(@"\s*[\(\[\{][^\)\]\}]*[\)\]\}]");
        static readonly Regex DashSuffix = new Regex(@"\s+-\s+.*$");
        static readonly Regex Featuring = new Regex(@"\s+(feat\.?|ft\.?|featuring)\s+.*$", RegexOptions.IgnoreCase);
        static readonly Regex Word = new Regex(@"[\p{L}\p{N}]+");

        /// <summary>"Song (Remastered 2011)", "Song - Live" and "Song feat. X" all become "Song".</summary>
        public static string CleanTitle(string title)
        {
            string clean = Featuring.Replace(DashSuffix.Replace(Brackets.Replace(title, ""), ""), "").Trim();
            return clean.Length == 0 ? title.Trim() : clean;
        }

        public static double TitleSimilarity(string a, string b) =>
            Math.Max(Similarity(a, b), Similarity(CleanTitle(a), CleanTitle(b)));

        public static double ArtistSimilarity(string a, string b)
        {
            var x = Words(a);
            var y = Words(b);
            if (x.Count == 0 || y.Count == 0) { return 0; }
            // "Queen" playing with "Queen & David Bowie" is still Queen
            if (x.IsSubsetOf(y) || y.IsSubsetOf(x)) { return Math.Max(0.8, Dice(x, y)); }
            return Dice(x, y);
        }

        public static double Score(LrcLibTrack track, LyricsQuery query)
        {
            double score = 40 * TitleSimilarity(query.Title, track.TrackName);
            if (query.Artist != null) { score += 25 * ArtistSimilarity(query.Artist, track.ArtistName); }
            if (query.Album != null && Fold(query.Album) == Fold(track.AlbumName)) { score += 5; }

            if (query.DurationSec > 0 && track.DurationSec > 0)
            {
                double off = Math.Abs(query.DurationSec - track.DurationSec);
                if (off <= DurationExactSec) { score += 30; }
                else if (off > DurationWrongSec) { score -= 30; }
                else { score += 30 * Math.Max(0, 1 - (off - DurationExactSec) / (DurationGiveUpSec - DurationExactSec)); }
            }

            if (track.HasSynced) { score += 20; }
            else if (track.HasPlain) { score += 5; }
            else if (!track.Instrumental) { score -= 100; } // nothing to show
            return score;
        }

        public static List<LrcLibTrack> Rank(IEnumerable<LrcLibTrack> tracks, LyricsQuery query) =>
            tracks.Select(t => (Track: t, Score: Score(t, query)))
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Track.Id)
                .Select(x => x.Track)
                .ToList();

        /// <summary>The first ranked result that is plainly the same song, or null: wrong lyrics are worse than none.</summary>
        public static LrcLibTrack? Best(IReadOnlyList<LrcLibTrack> ranked, LyricsQuery query) =>
            ranked.FirstOrDefault(t =>
                (t.HasSynced || t.HasPlain || t.Instrumental)
                && TitleSimilarity(query.Title, t.TrackName) >= MinTitleSimilarity
                && (query.Artist == null || ArtistSimilarity(query.Artist, t.ArtistName) >= MinArtistSimilarity));

        static double Similarity(string a, string b)
        {
            if (Fold(a) == Fold(b)) { return 1; }
            return Dice(Words(a), Words(b));
        }

        static double Dice(HashSet<string> x, HashSet<string> y)
        {
            if (x.Count == 0 || y.Count == 0) { return 0; }
            return 2.0 * x.Count(y.Contains) / (x.Count + y.Count);
        }

        static HashSet<string> Words(string s) => new HashSet<string>(Word.Matches(Fold(s)).Cast<Match>().Select(m => m.Value));

        static string Fold(string s)
        {
            var builder = new StringBuilder();
            foreach (char c in s.Replace("&", " and ").Normalize(NormalizationForm.FormD))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) { builder.Append(c); }
            }
            return Regex.Replace(builder.ToString().ToLowerInvariant(), @"\s+", " ").Trim();
        }
    }

    /// <summary>Searches lrclib.net, a free lyrics database with no account or key.</summary>
    public static class LrcLibClient
    {
        const string SearchUrl = "https://lrclib.net/api/search?";
        static readonly HttpClient http = CreateClient();

        static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MusicBay (https://github.com/ssenwako/MusicBay)"); // LRCLIB asks clients to name themselves
            return client;
        }

        /// <summary>Unranked results, empty when LRCLIB knows nothing. Throws when LRCLIB cannot be reached.</summary>
        public static async Task<List<LrcLibTrack>> SearchAsync(LyricsQuery query, CancellationToken token = default)
        {
            var results = await Get(Fields(query.Title, query.Artist), token);
            string clean = LrcLibMatch.CleanTitle(query.Title);
            if (results.Count == 0 && clean != query.Title) { results = await Get(Fields(clean, query.Artist), token); }
            // free text also finds songs whose artist is spelled differently
            if (results.Count == 0 && query.Artist != null) { results = await Get("q=" + Uri.EscapeDataString(query.Artist + " " + clean), token); }
            return results;
        }

        static string Fields(string title, string? artist) =>
            "track_name=" + Uri.EscapeDataString(title) + (artist == null ? "" : "&artist_name=" + Uri.EscapeDataString(artist));

        static async Task<List<LrcLibTrack>> Get(string parameters, CancellationToken token)
        {
            using var response = await http.GetAsync(SearchUrl + parameters, token);
            response.EnsureSuccessStatusCode();
            return ParseResults(await response.Content.ReadAsStringAsync());
        }

        public static List<LrcLibTrack> ParseResults(string json) =>
            JsonNode.Parse(json) is JsonArray array
                ? array.Where(n => n != null).Select(n => LrcLibTrack.FromJson(n!)).ToList()
                : new List<LrcLibTrack>();
    }
}
