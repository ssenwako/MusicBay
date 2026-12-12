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

using Android.Content;
using Common;
using Seeker.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Seeker.Player
{
    /// <summary>What is kept for one song: the lyrics picked, or none found, and when LRCLIB was asked.</summary>
    public class SavedLyrics
    {
        /// <summary>Null when LRCLIB had nothing that fits.</summary>
        public LrcLibTrack Track;
        /// <summary>Picked by the user from the other results, so never replaced by a new search.</summary>
        public bool Chosen;
        public DateTime Checked;
    }

    /// <summary>Lyrics from LRCLIB, off by default because it sends what is playing to lrclib.net.
    /// Each song gets one JSON file in app storage, named after its tags, so a rescan of the library keeps them.</summary>
    public static class Lyrics
    {
        const string PrefsName = "musicbay_lyrics";
        const string EnabledKey = "enabled";
        const string FolderName = "lyrics";
        static readonly TimeSpan RetryNotFoundAfter = TimeSpan.FromDays(7); // LRCLIB grows; a miss is not forever

        // one search per song at a time: the service fetches when a song starts while the lyrics page may ask too
        static readonly Dictionary<string, Task<SavedLyrics>> running = new Dictionary<string, Task<SavedLyrics>>();
        // the last search's results, for the other-lyrics sheet; only one, they carry every result's full lyrics
        static readonly object candidatesLock = new object();
        static string candidatesKey;
        static List<LrcLibTrack> candidates;

        public static bool Enabled(Context context) => Prefs(context).GetBoolean(EnabledKey, false);
        public static void SetEnabled(Context context, bool enabled) => Prefs(context).Edit().PutBoolean(EnabledKey, enabled).Apply();

        /// <summary>Called when a song starts: finds and saves its lyrics in the background, so they are ready when asked for.</summary>
        public static void Prefetch(Context context, Song song)
        {
            if (song == null || !Enabled(context)) { return; }
            var app = context.ApplicationContext;
            Task.Run(async () =>
            {
                try { await GetAsync(app, song); }
                catch (Exception ex) { Logger.Debug("lyrics: could not search for " + song.Title + ": " + ex.Message); }
            });
        }

        /// <summary>The saved lyrics, or LRCLIB's best match, which is then saved. Throws when LRCLIB cannot be reached.</summary>
        public static Task<SavedLyrics> GetAsync(Context context, Song song, bool searchAgain = false)
        {
            if (!searchAgain)
            {
                var saved = Load(context, song);
                if (saved != null && (saved.Track != null || saved.Chosen || DateTime.UtcNow - saved.Checked < RetryNotFoundAfter)) { return Task.FromResult(saved); }
            }
            string key = Key(context, song);
            lock (running)
            {
                if (running.TryGetValue(key, out var task) && !task.IsCompleted) { return task; }
                task = Search(context.ApplicationContext, song, key, fresh: searchAgain);
                running[key] = task;
                return task;
            }
        }

        static async Task<SavedLyrics> Search(Context context, Song song, string key, bool fresh)
        {
            try
            {
                var query = QueryFor(context, song);
                var ranked = await Candidates(key, query, fresh);
                var saved = new SavedLyrics { Track = LrcLibMatch.Best(ranked, query), Checked = DateTime.UtcNow };
                Store(context, key, saved);
                return saved;
            }
            finally
            {
                lock (running) { running.Remove(key); }
            }
        }

        /// <summary>Every LRCLIB result for the song, most relevant first.</summary>
        public static Task<List<LrcLibTrack>> CandidatesAsync(Context context, Song song) =>
            Candidates(Key(context, song), QueryFor(context, song), fresh: false);

        static async Task<List<LrcLibTrack>> Candidates(string key, LyricsQuery query, bool fresh)
        {
            lock (candidatesLock)
            {
                if (!fresh && candidatesKey == key) { return candidates; }
            }
            var ranked = LrcLibMatch.Rank(await LrcLibClient.SearchAsync(query), query);
            lock (candidatesLock)
            {
                candidatesKey = key;
                candidates = ranked;
            }
            return ranked;
        }

        /// <summary>Keeps the user's pick as this song's lyrics from now on.</summary>
        public static SavedLyrics Choose(Context context, Song song, LrcLibTrack track)
        {
            var saved = new SavedLyrics { Track = track, Chosen = true, Checked = DateTime.UtcNow };
            Store(context, Key(context, song), saved);
            return saved;
        }

        static LyricsQuery QueryFor(Context context, Song song)
        {
            string unknownArtist = context.GetString(Resource.String.unknown_artist);
            return new LyricsQuery
            {
                Title = song.Title ?? "",
                Artist = string.IsNullOrWhiteSpace(song.Artist) || song.Artist == unknownArtist || song.Artist == "<unknown>" ? null : song.Artist,
                Album = string.IsNullOrWhiteSpace(song.Album) || song.Album == "<unknown>" ? null : song.Album,
                DurationSec = song.DurationMs / 1000.0,
            };
        }

        // the tags rather than the MediaStore ID, which changes when the library is rebuilt; a streamed song gets the same key as its download
        static string Key(Context context, Song song)
        {
            var query = QueryFor(context, song);
            string text = (query.Title + "\n" + query.Artist + "\n" + query.Album + "\n" + Math.Round(query.DurationSec)).ToLowerInvariant();
            return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }

        static string FilePath(Context context, string key)
        {
            string folder = Path.Combine(context.FilesDir.AbsolutePath, FolderName);
            Directory.CreateDirectory(folder);
            return Path.Combine(folder, key + ".json");
        }

        static SavedLyrics Load(Context context, Song song)
        {
            string path = FilePath(context, Key(context, song));
            if (!File.Exists(path)) { return null; }
            try
            {
                var json = JsonNode.Parse(File.ReadAllText(path));
                var track = json["track"];
                return new SavedLyrics
                {
                    Track = track == null ? null : LrcLibTrack.FromJson(track),
                    Chosen = json["chosen"]?.GetValue<bool>() ?? false,
                    Checked = DateTimeOffset.FromUnixTimeMilliseconds(json["checked"]?.GetValue<long>() ?? 0).UtcDateTime,
                };
            }
            catch (Exception ex)
            {
                Logger.Debug("lyrics: unreadable " + path + ": " + ex.Message);
                return null; // searched again and overwritten
            }
        }

        static void Store(Context context, string key, SavedLyrics saved)
        {
            var json = new JsonObject
            {
                ["checked"] = new DateTimeOffset(saved.Checked).ToUnixTimeMilliseconds(),
                ["chosen"] = saved.Chosen,
                ["track"] = saved.Track?.ToJson(),
            };
            // write then rename, so a crash mid-write cannot leave half a file
            string path = FilePath(context, key);
            File.WriteAllText(path + ".tmp", json.ToJsonString());
            File.Move(path + ".tmp", path, true);
        }

        static ISharedPreferences Prefs(Context context) => context.GetSharedPreferences(PrefsName, FileCreationMode.Private);
    }
}
