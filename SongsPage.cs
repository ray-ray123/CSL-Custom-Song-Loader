using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using RebirthClient.Common.Localization;
using RebirthClient.Common.Menu;
using RebirthClient.Menu.SettingsMenu;
using StageTourCustomSongs.Library;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace StageTourCustomSongs
{
    /// <summary>
    /// Adds a "Songs" tab to the game's settings: scan for songs, and list, add or remove song folders.
    /// Built from copies of the game's own tab, page and buttons, so it works with every controller.
    /// </summary>
    internal static class SongsPage
    {
        private const int MaxFolderRows = 200;

        private sealed class Row
        {
            public GameObject Object;
            public LocalizeText Text;
            public Action OnSubmit;
        }

        private static GameObject _page, _buttonTemplate, _headerTemplate;
        private static Transform _content;
        private static HierarchicalNavGroup _nav;
        private static readonly List<Row> Buttons = new(), Headers = new();
        private static readonly List<UnityAction> KeepAlive = new();
        private static int _buttonsUsed, _headersUsed;
        private static LocalizeText _status;
        private static string _shownStatus, _notice;

        public static void Apply(Harmony h)
        {
            void Post(string method, string postfix) =>
                Patches.Patch(h, AccessTools.Method(typeof(SettingsMenu), method), postfix: postfix, from: typeof(SongsPage));
            Post(nameof(SettingsMenu.Awake), nameof(Awake_Postfix));
            foreach (var m in new[] { nameof(SettingsMenu.ShowGeneralSettings), nameof(SettingsMenu.ShowAudioSettings), nameof(SettingsMenu.ShowGraphicsSettings),
                                      nameof(SettingsMenu.ShowAccountSettings), nameof(SettingsMenu.ShowCredits) })
                Post(m, nameof(OtherTab_Postfix));
            Patches.Patch(h, AccessTools.Method(typeof(NavManager), nameof(NavManager.Update)), postfix: nameof(Update_Postfix), from: typeof(SongsPage));
        }

        private static void Awake_Postfix(SettingsMenu __instance)
        {
            try { Build(__instance); }
            catch (Exception e) { Plugin.L.LogError("Could not add the Songs tab to the settings: " + e); }
        }

        private static void OtherTab_Postfix()
        {
            if (_page != null) _page.SetActive(false);
        }

        private static void Update_Postfix()
        {
            MainThread.Pump();
            if (_page == null || !_page.activeInHierarchy) return;
            var pages = _page.transform.parent;
            for (int i = 0; i < pages.childCount; i++)
            {
                var other = pages.GetChild(i).gameObject;
                if (other.activeSelf && other.name != _page.name) { _page.SetActive(false); return; } // another mod's page was opened
            }
            if (_status == null) return;
            var text = StatusText();
            if (text == _shownStatus) return;
            _shownStatus = text;
            _status.SetTextDirectly(text);
        }

        private static string StatusText() =>
            _notice ?? (SongLibrary.Status.Length == 0 && !Plugin.CustomSongsEnabled.Value ? "Custom songs are turned off" : SongLibrary.Status.Length > 0 ? Shorten(SongLibrary.Status, 60) : $"{SongLibrary.Count:N0} custom songs loaded");

        // ------------------------------------------------------------------ building

        private static void Build(SettingsMenu menu)
        {
            Buttons.Clear(); Headers.Clear(); KeepAlive.Clear();

            var sidebar = Child(menu.transform, "SafeZone/Sidebar");
            var general = Child(menu._generalSettingsTab.transform, "Viewport/Content");
            _buttonTemplate = Child(general, "CalibrateButton").gameObject;
            _headerTemplate = Child(general, "System Header").gameObject;

            // The page: a copy of the audio page with its rows taken out.
            _page = Object.Instantiate(menu._audioSettingsTab, menu._audioSettingsTab.transform.parent, false);
            _page.name = "CustomSongsSettings";
            _page.SetActive(false);
            SetText(Child(_page.transform, "TitleSection/Title"), "Songs");
            SetText(Child(_page.transform, "TitleSection/Subtitle"), "Custom songs and where they are loaded from");
            _content = Child(_page.transform, "Viewport/Content");
            for (int i = _content.childCount - 1; i >= 0; i--) Object.DestroyImmediate(_content.GetChild(i).gameObject);
            _nav = _content.GetComponent<HierarchicalNavGroup>();

            // The tab button, placed above Credits.
            var tab = Object.Instantiate(Child(sidebar, "Audio").gameObject, sidebar, false);
            tab.name = "CustomSongs";
            tab.transform.SetSiblingIndex(Child(sidebar, "Credits").GetSiblingIndex());
            SetText(Child(tab.transform, "ButtonText"), "Songs");
            var button = tab.GetComponent<ButtonNavigatable>();
            ClearEvents(button);
            button.AddOnSelectedListener(Keep(Show));
            button.AddOnSubmitListener(Keep(() => _nav.Focus()));
            sidebar.GetComponent<HierarchicalNavGroup>()?.SetHierarchyDirty();
            Plugin.Verbose("Songs tab added to the settings");
        }

        private static Transform Child(Transform parent, string path) =>
            parent.Find(path) ?? throw new InvalidOperationException($"'{path}' not found in the settings menu (the game may have updated)");

        private static void SetText(Transform t, string text) => t.GetComponent<LocalizeText>().SetTextDirectly(text);

        private static UnityAction Keep(Action action)
        {
            UnityAction ua = (Action)(() =>
            {
                try { action(); }
                catch (Exception e) { Plugin.L.LogError("Songs page: " + e); }
            });
            KeepAlive.Add(ua);
            return ua;
        }

        /// <summary>Drops what the copied button used to do.</summary>
        private static void ClearEvents(ButtonNavigatable b)
        {
            b._onSubmit = new Button.ButtonClickedEvent();
            b._onSelected = new UnityEvent();
        }

        private static void Show()
        {
            var pages = _page.transform.parent;
            for (int i = 0; i < pages.childCount; i++)
            {
                var other = pages.GetChild(i).gameObject;
                if (other.name != _page.name) other.SetActive(false);
            }
            if (!_page.activeSelf)
            {
                if (!SongLibrary.Scanning) Plugin.ReloadConfig();
                _notice = null;
                _page.SetActive(true);
                ShowMain(false);
            }
        }

        // ------------------------------------------------------------------ rows

        private static void Begin() { _buttonsUsed = _headersUsed = 0; _status = null; _shownStatus = null; }

        private static LocalizeText Header(string text) => Use(Headers, ref _headersUsed, _headerTemplate, text, null).Text;

        private static void Button(string text, Action onSubmit) => Use(Buttons, ref _buttonsUsed, _buttonTemplate, text, onSubmit);

        private static Row Use(List<Row> pool, ref int used, GameObject template, string text, Action onSubmit)
        {
            Row row;
            if (used < pool.Count) row = pool[used];
            else
            {
                var go = Object.Instantiate(template, _content, false);
                row = new Row { Object = go, Text = go.GetComponentInChildren<LocalizeText>(true) };
                var nav = go.GetComponent<ButtonNavigatable>();
                if (nav != null)
                {
                    ClearEvents(nav);
                    var mine = row;
                    // Next frame: the action may hide the very button that is being pressed.
                    nav.AddOnSubmitListener(Keep(() => { var act = mine.OnSubmit; if (act != null) MainThread.Post(act); }));
                }
                pool.Add(row);
            }
            used++;
            row.OnSubmit = onSubmit;
            row.Object.SetActive(true);
            row.Object.transform.SetAsLastSibling();
            row.Text.SetTextDirectly(text);
            return row;
        }

        private static void End(bool selectFirst)
        {
            for (int i = _buttonsUsed; i < Buttons.Count; i++) Buttons[i].Object.SetActive(false);
            for (int i = _headersUsed; i < Headers.Count; i++) Headers[i].Object.SetActive(false);
            _nav.SetHierarchyDirty();
            if (!selectFirst) return;
            MainThread.Post(() => MainThread.Post(() =>
            {
                if (_page.activeInHierarchy && _nav.ElementCount > 0) _nav.SelectElement(0);
            }));
        }

        /// <summary>Keeps the start and end of long paths. Angle brackets would be read as text formatting.</summary>
        private static string Shorten(string s, int max = 48)
        {
            s = s.Replace('<', '(').Replace('>', ')');
            if (s.Length <= max) return s;
            int head = max / 3;
            return s.Substring(0, head) + "..." + s.Substring(s.Length - (max - head - 3));
        }

        // ------------------------------------------------------------------ main view

        private static void ShowMain(bool selectFirst = true)
        {
            Begin();
            Header("Library");
            Toggle("Custom songs: ", Plugin.CustomSongsEnabled, "on", "off");
            Button("Scan for songs", () => { _notice = null; Plugin.ReloadConfig(); SongLibrary.StartRescan(); ShowMain(false); });
            _status = Header(_shownStatus = StatusText());
            Toggle("Same song in two folders: ", Plugin.AllowDuplicateSongs, "show both", "show one");
            Header("Song folders");
            Button("Add a folder", () => { _notice = null; ShowBrowser(null); });
            var folders = Plugin.SongFolders();
            for (int i = 0; i < folders.Count; i++)
            {
                var folder = folders[i];
                bool main = i == 0;
                string label = Shorten(folder) + (Directory.Exists(folder) ? main ? " (main)" : "" : " (not found)");
                Button(label, () =>
                {
                    if (main) _notice = "The main folder is set in the config file";
                    else ShowRemove(folder);
                });
            }
            End(selectFirst);
        }

        /// <summary>A button that flips a setting and updates the song list.</summary>
        private static void Toggle(string label, BepInEx.Configuration.ConfigEntry<bool> setting, string on, string off) =>
            Button(label + (setting.Value ? on : off), () =>
            {
                if (Busy()) return;
                setting.Value = !setting.Value; // also saves the config file
                _notice = null;
                SongLibrary.StartRescan();
                ShowMain(false);
            });

        private static void ShowRemove(string folder)
        {
            if (Busy()) return;
            Begin();
            Header("Stop loading songs from this folder?");
            Header(Shorten(folder));
            Button("Keep it", () => ShowMain());
            Button("Remove from the list (no files are deleted)", () =>
            {
                Plugin.RemoveSongFolder(folder);
                Plugin.L.LogInfo($"Song folder removed: {folder}");
                _notice = null;
                SongLibrary.StartRescan();
                ShowMain();
            });
            End(true);
        }

        private static bool Busy()
        {
            if (!SongLibrary.Scanning) return false;
            _notice = null; // the status line shows how far the scan is
            ShowMain(false);
            return true;
        }

        // ------------------------------------------------------------------ folder browser

        private static void ShowBrowser(string path)
        {
            if (Busy()) return;
            var entries = new List<(string label, string path)>();
            try
            {
                if (path == null)
                {
                    foreach (var place in new[] { Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.DesktopDirectory })
                    {
                        var p = Environment.GetFolderPath(place);
                        if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) entries.Add((Shorten(p), p));
                    }
                    foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady)) entries.Add(("Drive " + d.Name, d.RootDirectory.FullName));
                }
                else
                {
                    var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
                    entries.AddRange(Directory.EnumerateDirectories(path, "*", options)
                        .OrderBy(d => d, StringComparer.CurrentCultureIgnoreCase).Select(d => (Shorten(Path.GetFileName(d)), d)));
                }
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning($"Could not open {path}: {e.Message}");
                _notice = "That folder could not be opened";
                ShowMain();
                return;
            }

            Begin();
            Header(path == null ? "Choose where your songs are" : Shorten(path));
            if (path != null)
            {
                Button("Add this folder", () => Add(path));
                Button("Up one level", () => ShowBrowser(Path.GetDirectoryName(path.TrimEnd('\\', '/'))));
            }
            Button("Cancel", () => ShowMain());
            foreach (var (label, target) in entries.Take(MaxFolderRows)) Button(label, () => ShowBrowser(target));
            if (entries.Count > MaxFolderRows) Header($"and {entries.Count - MaxFolderRows:N0} more folders");
            End(true);
        }

        private static void Add(string path)
        {
            var covering = Plugin.SongFolders().FirstOrDefault(f => Plugin.IsInside(path, f));
            if (covering != null) _notice = Plugin.SamePath(covering, path) ? "That folder is already in the list" : "Already loaded as part of " + Shorten(covering, 36);
            else
            {
                Plugin.AddSongFolder(path);
                Plugin.L.LogInfo($"Song folder added: {path}");
                _notice = null;
                SongLibrary.StartRescan();
            }
            ShowMain();
        }
    }
}
