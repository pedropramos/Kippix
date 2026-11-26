using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace KippixHelper
{
    /// <summary>
    /// The filter presets strip along the bottom edge of the home screen (the theme's KX_FilterBar,
    /// CustomControls/FilterPresetSelector.xaml), Solaris-style: Playnite's saved filters as pills, each with
    /// its icon. The strip is away until something is on it. In a Row layout, where a Down at the bottom of
    /// the games opens the library view (Settings › Home settings › Game cards and layout › Row: Down opens
    /// the library view), the strip sits between the two: the first Down puts the highlight on it (on the
    /// chosen preset), a second Down opens the library view, and Up or B go back to the game you left.
    /// In Free move the strip is one part: it moves as a whole, and "delete" hides it like any other part.
    /// </summary>
    public partial class ThemeApi
    {
        // ---------------- the switch ----------------

        /// <summary>Home settings › Logo, game info &amp; button hints › CURRENT FILTER › Show the filter presets bar.</summary>
        public bool ShowFilterBar
        {
            get { return settings.ShowFilterBar; }
            set { if (SetSetting(ref settings.ShowFilterBar, value) && value) HomePartBackOnTop("home.filterbar"); }
        }

        /// <summary>The strip shows on the home screen: not while a folder has the games (they're its own), and not over the library view.</summary>
        public bool FilterBarShown { get { return settings.ShowFilterBar && !FolderMode && !FolderInside && !LibraryOpen; } }

        /// <summary>(60 px) The room the strip takes at the bottom edge, for the geometry: the games sit clear of it while it can show
        /// on this screen. A stable take (not FilterBarShown): the library view's coming and going doesn't move the cards.</summary>
        private double FilterBarRoom { get { return settings.ShowFilterBar && !FolderMode && !FolderInside ? 60 : 0; } }

        // ---------------- getting there, and away ----------------

        /// <summary>Playnite's FilterPresetSelector control (the theme names it PART_FilterPresetSelector), when it's in the window.</summary>
        private static FrameworkElement FilterBar()
        {
            var win = Application.Current != null ? Application.Current.MainWindow : null;
            return win == null ? null : UiTools.FindByName(win, "PART_FilterPresetSelector");
        }

        /// <summary>True while one of the strip's presets has the highlight.</summary>
        private static bool FilterBarHasHighlight()
        {
            var bar = FilterBar();
            return bar != null && bar.IsKeyboardFocusWithin;
        }

        /// <summary>The highlight onto the strip: the chosen preset's pill, the first when none is. False when there's nothing to put it on.</summary>
        private bool FilterBarFocus()
        {
            try
            {
                var host = UiTools.FindByName(Application.Current.MainWindow, "PART_ItemsFilterPresets") as ItemsControl;
                if (host == null) return false;
                FrameworkElement pick = null;
                foreach (var item in host.Items)
                {
                    var t = item as ToggleButton;
                    if (t != null && t.IsChecked == true) { pick = t; break; }   // (Playnite's own control: a checked pill, wherever it is in the list)
                }
                if (pick == null)
                    foreach (var item in host.Items)
                    {
                        var fe = item as FrameworkElement;
                        if (fe != null && fe.Focusable) { pick = fe; break; }
                    }
                if (pick == null) return false;
                PlaySound("move");
                Keyboard.Focus(pick);
                return true;
            }
            catch (Exception ex) { logger.Warn("Kippix: filter bar, highlight: " + ex.Message); return false; }
        }

        /// <summary>A Down with nothing further below (from the games, or from a row under them): onto the strip instead of the library view, when it shows. True when the highlight went there.</summary>
        private bool FilterBarTakeDown(KeyEventArgs e)
        {
            if (e.IsRepeat || libraryDownHeld || IsPadRelease(e)) return false;   // (a held Down doesn't skip past the library view's spot)
            if (!FilterBarShown) return false;
            return FilterBarFocus();
        }

        /// <summary>Down while the strip has the highlight: the library view, as a Down at the games' bottom used to do on its own.</summary>
        private bool FilterBarDownKey(KeyEventArgs e)
        {
            if (e.Key != Key.Down || IsPadRelease(e)) return false;
            if (!settings.LibraryDownOpens || settings.HomeLayoutMode != 0 || LibraryOpen) return false;
            if (!FilterBarShown || !FilterBarHasHighlight()) return false;
            if (e.IsRepeat || libraryDownHeld) return false;
            return OpenLibraryView();
        }

        /// <summary>Up from the strip: back onto the game you left.</summary>
        private bool FilterBarUpKey(KeyEventArgs e)
        {
            if (e.Key != Key.Up || IsPadRelease(e) || e.IsRepeat) return false;
            if (!FilterBarHasHighlight()) return false;
            PlaySound("move");
            FocusSelectedCard();
            return true;
        }

        /// <summary>The strip fades away when nothing is on it, so Free move / Master edit would pick up an invisible thing:
        /// while it's being moved it shows, and the fade takes it back when it's put down.</summary>
        private static void FilterBarMoveLook(MasterElement el, bool moving)
        {
            if (el == null || el.Key != "home.filterbar") return;
            try
            {
                var bar = UiTools.FindByName(Application.Current.MainWindow, "KX_FilterBar");
                if (bar == null) return;
                bar.BeginAnimation(UIElement.OpacityProperty, null);   // (the fade's own animation lets go)
                bar.Opacity = moving || bar.IsMouseOver || bar.IsKeyboardFocusWithin ? 1 : 0;
            }
            catch (Exception) { }
        }

        /// <summary>B (Esc, Backspace) from the strip: back onto the game you left (a search still clears first, as B does everywhere on the home screen).</summary>
        private bool FilterBarBackKey(KeyEventArgs e)
        {
            if (e.IsRepeat || !IsBackKey(e) || IsPadRelease(e)) return false;
            if (!FilterBarHasHighlight() || HomeSearchShown) return false;
            PlaySound("back");
            FocusSelectedCard();
            return true;
        }
    }
}
