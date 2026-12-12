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

using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using Common;
using Google.Android.Material.BottomSheet;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Seeker.Player
{
    /// <summary>The playing song's lyrics, the line being sung highlighted. Slides in from the left of the player, as Sound does from the right.</summary>
    [Activity(Label = "@string/app_name", Theme = "@style/AppTheme.NoActionBar", Exported = false, ParentActivity = typeof(MainActivity))]
    public class LyricsActivity : ThemeableActivity
    {
        const int TickMs = 150;
        const int HoldAfterUserScrollMs = 3000; // reading ahead is not undone right away
        const float SyncedTextSp = 24f;
        const float PlainTextSp = 20f;
        const float OtherLineAlpha = 0.55f;
        const string Gap = "♪"; // a timed empty line is an instrumental break

        ScrollView scroll;
        LinearLayout linesHolder;
        View status;
        ProgressBar progress;
        TextView title, artist, message;
        Button retry;
        Handler handler;
        bool alive;
        long shownSongId = long.MinValue;
        SavedLyrics shown;
        List<LrcLine> lines = new List<LrcLine>();
        readonly List<TextView> lineViews = new List<TextView>();
        int highlighted = -1;
        long userScrolledAt = -HoldAfterUserScrollMs;
        bool needsRecentre;
        Color textColor, subduedColor;

        protected override void OnCreate(Bundle savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            SetContentView(Resource.Layout.activity_lyrics);
            handler = new Handler(Looper.MainLooper);
            textColor = new Color(PlayerFormat.ThemeColor(this, Resource.Attribute.cellTextColor));
            subduedColor = new Color(PlayerFormat.ThemeColor(this, Resource.Attribute.cellTextColorSubdued));

            title = FindViewById<TextView>(Resource.Id.lyrics_song_title);
            artist = FindViewById<TextView>(Resource.Id.lyrics_song_artist);
            scroll = FindViewById<ScrollView>(Resource.Id.lyrics_scroll);
            linesHolder = FindViewById<LinearLayout>(Resource.Id.lyrics_lines);
            status = FindViewById(Resource.Id.lyrics_status);
            progress = FindViewById<ProgressBar>(Resource.Id.lyrics_progress);
            message = FindViewById<TextView>(Resource.Id.lyrics_message);
            retry = FindViewById<Button>(Resource.Id.lyrics_retry);

            FindViewById(Resource.Id.lyrics_back).Click += (s, e) => Finish();
            FindViewById(Resource.Id.lyrics_versions).Click += (s, e) => ShowVersions();
            retry.Click += (s, e) => { if (Playback.Current != null) { Load(Playback.Current, searchAgain: true); } };
            scroll.Touch += (s, e) =>
            {
                userScrolledAt = SystemClock.UptimeMillis();
                needsRecentre = true;
                e.Handled = false; // still scrolls
            };
            // room under the last line, so it too can rise to where the line being sung sits
            scroll.Post(() => linesHolder.SetPadding(linesHolder.PaddingLeft, linesHolder.PaddingTop, linesHolder.PaddingRight, scroll.Height * 2 / 3));
        }

        protected override void OnStart()
        {
            base.OnStart();
            alive = true;
            Playback.Changed += Refresh;
            Refresh();
            Tick();
        }

        protected override void OnStop()
        {
            alive = false;
            Playback.Changed -= Refresh;
            base.OnStop();
        }

        public override void Finish()
        {
            base.Finish();
            OverridePendingTransition(Resource.Animation.mb_pop_in_reverse, Resource.Animation.mb_pop_out_reverse);
        }

        void Refresh()
        {
            var song = Playback.Current;
            if (song == null) { Finish(); return; }
            if (song.Id == shownSongId) { return; }
            title.Text = song.Title;
            artist.Text = song.Artist;
            Load(song, searchAgain: false);
        }

        async void Load(Song song, bool searchAgain)
        {
            shownSongId = song.Id;
            ShowStatus(GetString(Resource.String.lyrics_searching), busy: true, canRetry: false);
            SavedLyrics saved;
            try
            {
                var context = ApplicationContext;
                saved = await Task.Run(() => Lyrics.GetAsync(context, song, searchAgain));
            }
            catch (Exception)
            {
                if (song.Id == shownSongId && !IsDestroyed) { ShowStatus(GetString(Resource.String.lyrics_failed), busy: false, canRetry: true); }
                return;
            }
            if (song.Id != shownSongId || IsDestroyed) { return; }
            Show(saved);
        }

        void Show(SavedLyrics saved)
        {
            shown = saved;
            var track = saved.Track;
            lines = track != null && track.HasSynced ? Lrc.Parse(track.SyncedLyrics) : new List<LrcLine>();
            linesHolder.RemoveAllViews();
            lineViews.Clear();
            highlighted = -1;
            scroll.ScrollTo(0, 0);

            if (lines.Count > 0)
            {
                foreach (var line in lines) { AddLine(string.IsNullOrEmpty(line.Text) ? Gap : line.Text, SyncedTextSp, line.TimeMs); }
            }
            else if (track != null && track.HasPlain)
            {
                var note = AddLine(GetString(Resource.String.lyrics_not_synced), 13f, -1);
                note.SetTextColor(subduedColor);
                foreach (var text in track.PlainLyrics.Split('\n')) { AddLine(text.TrimEnd('\r'), PlainTextSp, -1).SetTextColor(textColor); }
            }
            else
            {
                bool instrumental = track != null && track.Instrumental;
                ShowStatus(GetString(instrumental ? Resource.String.lyrics_instrumental : Resource.String.lyrics_not_found), busy: false, canRetry: !instrumental);
                return;
            }
            status.Visibility = ViewStates.Gone;
            scroll.Visibility = ViewStates.Visible;
            needsRecentre = true;
            UpdateHighlight();
        }

        TextView AddLine(string text, float sp, long timeMs)
        {
            var view = new TextView(this) { Text = text };
            view.SetTextSize(ComplexUnitType.Sp, sp);
            view.SetTextColor(subduedColor);
            view.Alpha = timeMs >= 0 ? OtherLineAlpha : 1f;
            int pad = (int)(8 * Resources.DisplayMetrics.Density);
            view.SetPadding(0, pad, 0, pad);
            if (timeMs >= 0)
            {
                view.Typeface = Typeface.Create("sans-serif-medium", TypefaceStyle.Normal);
                // tap a line to sing from there
                view.Clickable = true;
                view.Click += (s, e) => { Playback.SeekTo((int)timeMs); userScrolledAt = -HoldAfterUserScrollMs; needsRecentre = true; };
            }
            linesHolder.AddView(view);
            if (timeMs >= 0) { lineViews.Add(view); }
            return view;
        }

        void ShowStatus(string text, bool busy, bool canRetry)
        {
            lines = new List<LrcLine>();
            lineViews.Clear();
            linesHolder.RemoveAllViews();
            scroll.Visibility = ViewStates.Gone;
            status.Visibility = ViewStates.Visible;
            progress.Visibility = busy ? ViewStates.Visible : ViewStates.Gone;
            message.Text = text;
            retry.Visibility = canRetry ? ViewStates.Visible : ViewStates.Gone;
        }

        void Tick()
        {
            if (!alive) { return; }
            UpdateHighlight();
            handler.PostDelayed(Tick, TickMs);
        }

        void UpdateHighlight()
        {
            if (lineViews.Count == 0) { return; }
            int index = Lrc.IndexAt(lines, Playback.PositionMs);
            if (index != highlighted)
            {
                if (highlighted >= 0 && highlighted < lineViews.Count) { Dim(lineViews[highlighted]); }
                if (index >= 0)
                {
                    lineViews[index].SetTextColor(textColor);
                    lineViews[index].Alpha = 1f;
                }
                highlighted = index;
                needsRecentre = true;
            }
            // lines just added have no position until laid out; the next tick scrolls instead
            if (needsRecentre && !linesHolder.IsLayoutRequested && SystemClock.UptimeMillis() - userScrolledAt > HoldAfterUserScrollMs)
            {
                needsRecentre = false;
                // the line being sung sits a third of the way down, like a karaoke screen
                int top = highlighted >= 0 ? lineViews[highlighted].Top : 0;
                scroll.SmoothScrollTo(0, Math.Max(0, top - scroll.Height / 3));
            }
        }

        void Dim(TextView view)
        {
            view.SetTextColor(subduedColor);
            view.Alpha = OtherLineAlpha;
        }

        async void ShowVersions()
        {
            var song = Playback.Current;
            if (song == null) { return; }
            var sheet = new BottomSheetDialog(this, Resource.Style.SeekerBottomSheetDialog);
            var view = LayoutInflater.Inflate(Resource.Layout.sheet_lyrics_versions, null);
            var sheetProgress = view.FindViewById(Resource.Id.versions_progress);
            var sheetMessage = view.FindViewById<TextView>(Resource.Id.versions_message);
            var list = view.FindViewById<LinearLayout>(Resource.Id.versions_list);
            sheet.SetContentView(view);
            sheet.Show();

            List<LrcLibTrack> found;
            try
            {
                var context = ApplicationContext;
                found = await Task.Run(() => Lyrics.CandidatesAsync(context, song));
            }
            catch (Exception)
            {
                found = null;
            }
            if (!sheet.IsShowing || IsDestroyed) { return; }
            sheetProgress.Visibility = ViewStates.Gone;
            if (found == null || found.Count == 0)
            {
                sheetMessage.Text = GetString(found == null ? Resource.String.lyrics_failed : Resource.String.lyrics_versions_none);
                sheetMessage.Visibility = ViewStates.Visible;
                return;
            }
            foreach (var track in found)
            {
                var row = LayoutInflater.Inflate(Resource.Layout.row_lyrics_version, list, false);
                row.FindViewById<TextView>(Resource.Id.version_title).Text = track.TrackName;
                row.FindViewById<TextView>(Resource.Id.version_detail).Text = Describe(track);
                bool current = shown?.Track != null && shown.Track.Id == track.Id;
                row.FindViewById(Resource.Id.version_check).Visibility = current ? ViewStates.Visible : ViewStates.Invisible;
                row.Click += (s, e) =>
                {
                    sheet.Dismiss();
                    if (Playback.Current?.Id != song.Id) { return; } // the song changed while choosing
                    Show(Lyrics.Choose(this, song, track));
                };
                list.AddView(row);
            }
        }

        string Describe(LrcLibTrack track)
        {
            var parts = new List<string> { track.ArtistName };
            if (!string.IsNullOrWhiteSpace(track.AlbumName)) { parts.Add(track.AlbumName); }
            if (track.DurationSec > 0) { parts.Add(PlayerFormat.Duration((long)(track.DurationSec * 1000))); }
            parts.Add(GetString(track.HasSynced ? Resource.String.lyrics_synced
                : track.HasPlain ? Resource.String.lyrics_plain
                : Resource.String.lyrics_instrumental));
            return string.Join(" · ", parts);
        }
    }
}
