using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx.Unity.IL2CPP.Hook;
using HarmonyLib;
using Il2CppInterop.Common;
using RebirthClient.Common;
using RebirthClient.Common.Input;
using RebirthClient.Common.Menu;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Song;
using Song.Cache;

namespace StageTourCustomSongs
{
    /// <summary>
    /// Hold yellow and strum in the song list to jump between letters. A native detour is used because the
    /// menu input is a struct with a reference inside, which Harmony can't pass through safely.
    /// </summary>
    internal static unsafe class LetterJump
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate byte HandleFn(IntPtr self, IntPtr player, IntPtr input, IntPtr methodInfo);

        private static HandleFn _hook, _original;
        private static INativeDetour _detour;
        private static SongList _list;
        private static NavGroup _group;
        private static IntPtr _groupPtr;
        private static bool _jumped; // since yellow went down

        private const int YellowBit = 1 << (int)MenuAction.Yellow;

        public static void Apply(Harmony h)
        {
            if (!Plugin.LetterJumpEnabled.Value) return;
            Patches.Patch(h, AccessTools.Method(typeof(SongList), nameof(SongList.SetList)), postfix: nameof(SetList_Postfix), from: typeof(LetterJump));
            try
            {
                var method = typeof(NavGroup).GetMethod(nameof(NavGroup.HandleMenuActionWithoutOverride));
                var info = (IntPtr)Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(method).GetValue(null);
                _hook = Hook;
                _detour = INativeDetour.CreateAndApply(*(IntPtr*)info, _hook, out _original);
            }
            catch (Exception e) { Plugin.L.LogError("Hold-yellow letter jump is unavailable: " + e.Message); }
        }

        private static void SetList_Postfix(SongList __instance)
        {
            _list = __instance;
            _group = __instance.NavGroup;
            _groupPtr = _group != null ? _group.Pointer : IntPtr.Zero;
        }

        private static byte Hook(IntPtr self, IntPtr player, IntPtr input, IntPtr methodInfo)
        {
            if (self == _groupPtr && self != IntPtr.Zero && input != IntPtr.Zero)
            {
                try { if (Handle(input)) return 1; }
                catch (Exception e) { Plugin.Verbose("Letter jump: " + e.Message); }
            }
            return _original(self, player, input, methodInfo);
        }

        private static bool Handle(IntPtr input)
        {
            // MenuInput: control, time, action (byte at 0x10), state (int at 0x14)
            var action = (MenuAction)(*(byte*)(input + 0x10));
            var state = (MenuInputState)(*(int*)(input + 0x14));

            if (action == MenuAction.Yellow)
            {
                if (state == MenuInputState.Press) { _jumped = false; return false; }
                if (!_jumped) return false;
                if (state == MenuInputState.Release) { SetYellowUp(); _jumped = false; }
                return true; // yellow was used for jumping, so it doesn't also open its menu
            }

            if (action != MenuAction.Up && action != MenuAction.Down) return false;
            if (!YellowDown()) return false;
            if (state == MenuInputState.Press || state == MenuInputState.Repeat)
            {
                if (!Jump(action == MenuAction.Down)) return false;
                _jumped = true;
                return true;
            }
            return _jumped;
        }

        private static bool YellowDown()
        {
            var mask = _group._inputProcessor?._pressedButtonMask;
            if (mask == null) return false;
            for (int i = 0; i < mask.Length; i++) if ((mask[i] & YellowBit) != 0) return true;
            return false;
        }

        private static void SetYellowUp()
        {
            var mask = _group._inputProcessor?._pressedButtonMask;
            if (mask == null) return;
            for (int i = 0; i < mask.Length; i++) mask[i] &= ~YellowBit;
        }

        // ------------------------------------------------------------------ finding the next letter

        [StructLayout(LayoutKind.Sequential)]
        private struct Index { public short Section, SubSection, Song; } // SongContainer.SectionIndex, -1 = none

        /// <summary>False when the list isn't in lettered sections (search results, playlists): strum as usual.</summary>
        private static bool Jump(bool down)
        {
            var sort = SongList.Sort;
            if (sort == SongAttribute.Playlist || (_list._searching != null && _list._searching.IsActive)) return false;
            var songs = GlobalVariables.Songs?.Cache;
            var sections = songs?._currentSections;
            var indices = songs?._sectionIndices;
            if (sections == null || indices == null) return false;

            // List<T>: items array at 0x10, size at 0x18; array elements start at 0x20.
            IntPtr list = indices.Pointer, array = *(IntPtr*)(list + 0x10);
            int count = Math.Min(*(int*)(list + 0x18), _group.ElementCount);
            int current = _group.SelectedElement;
            if (array == IntPtr.Zero || current < 0 || current >= count) return false;
            var items = (Index*)(array + 0x20);

            int cachedSection = -1;
            string cachedKey = null;
            string KeyAt(int i)
            {
                int s = items[i].Section;
                if (s != cachedSection) { cachedKey = Key(sections[s], sort); cachedSection = s; }
                return cachedKey;
            }

            string from = KeyAt(current);
            int target = current, step = down ? 1 : -1;
            while (target >= 0 && target < count && KeyAt(target) == from) target += step;
            if (target < 0 || target >= count) target = down ? FirstOf(items, count, 0, KeyAt) : LastGroup(count, KeyAt); // wrap around
            else if (!down) while (target > 0 && KeyAt(target - 1) == KeyAt(target)) target--;

            target = FirstOf(items, count, target, KeyAt);
            if (target != current) _group.SelectElement(target, true, SelectionOrigin.Navigation);
            return true;
        }

        private static int LastGroup(int count, Func<int, string> keyAt)
        {
            int i = count - 1;
            while (i > 0 && keyAt(i - 1) == keyAt(i)) i--;
            return i;
        }

        /// <summary>The first song at or after start with the same letter, or start itself if its section is closed.</summary>
        private static int FirstOf(Index* items, int count, int start, Func<int, string> keyAt)
        {
            string key = keyAt(start);
            for (int i = start; i < count && keyAt(i) == key; i++) if (items[i].Song >= 0) return i;
            return start;
        }

        private static string Key(SongSection section, SongAttribute sort)
        {
            string name = section?.Name ?? "";
            if (sort != SongAttribute.Name && sort != SongAttribute.Artist && sort != SongAttribute.Album)
                return name + "|" + section?.LocalizationKey + "|" + section?.UnlocalizedSuffix;
            return Letter(name);
        }

        /// <summary>The letter a title is filed under: ignores "The", accents and case; "#" for anything else.</summary>
        internal static string Letter(string name)
        {
            name = name.Trim();
            if (name.StartsWith("The ", StringComparison.OrdinalIgnoreCase)) name = name.Substring(4);
            foreach (char c in name.Normalize(NormalizationForm.FormD))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
                if (char.IsLetter(c)) return char.ToUpperInvariant(c).ToString();
                if (char.IsDigit(c)) return "#";
            }
            return "#";
        }
    }
}
