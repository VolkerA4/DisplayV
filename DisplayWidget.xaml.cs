using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Gaming.XboxGameBar;
using Windows.Foundation;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Navigation;

namespace DisplayV
{
    // One entry in the refresh rate, resolution and projection dropdowns.
    internal sealed class Option
    {
        public string Label { get; set; }
        public object Value { get; set; }
        public override string ToString() => Label;
    }

    public sealed partial class DisplayWidget : Page
    {
        // Display settings changed elsewhere (Settings, Win+P, a game) show up within one poll.
        private const int PollIntervalMs = 2000;
        private const int ModesPollEvery = 5;   // the mode list rarely changes and is the slow part of a snapshot
        private const int ActionErrorMs = 5000; // how long an error from a click stays up before polls replace it
        private const string MainOnlySetting = "HdrMainOnly";
        private const string SelectedDisplaySetting = "SelectedDisplay";
        private const string HiddenSetting = "HiddenElements"; // keys of the controls turned off in settings, "|" separated
        private const string DefaultHidden = "Sdr|Scale";

        private static readonly (string Label, int Topology)[] Projections =
        {
            ("PC screen only", 1),
            ("Duplicate", 2),
            ("Extend", 4),
            ("Second screen only", 8),
        };

        private readonly DispatcherTimer pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(PollIntervalMs) };
        private readonly HashSet<Slider> dragging = new HashSet<Slider>();
        private readonly HashSet<Slider> hovered = new HashSet<Slider>();

        private bool mainOnly;
        private string selectedId;
        private List<DisplayInfo> displays = new List<DisplayInfo>();
        private string modesId; // display the current mode list belongs to
        private List<DisplayMode> modes = new List<DisplayMode>();
        private DisplayMode currentMode;

        private int? pendingSdr;
        private bool sendingSdr;
        private int changing; // changes in flight: polls wait so they don't flip the controls back mid-change
        private string actionError;
        private DateTime actionErrorUntil;

        private bool updatingUi;
        private bool snapshotting;
        private bool pollQueued;
        private bool pollQueuedModes;
        private int pollCount;

        public DisplayWidget()
        {
            InitializeComponent();

            mainOnly = LoadSetting(MainOnlySetting) as bool? ?? true; // HDR on the main display only by default
            selectedId = LoadSetting(SelectedDisplaySetting) as string;
            // Until the user changes anything, SDR brightness and scale start hidden.
            hidden = new HashSet<string>(((LoadSetting(HiddenSetting) as string) ?? DefaultHidden)
                .Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries));
            // The three HDR tiles used to be hidden one by one; they now share one "HdrControls" option.
            hidden.ExceptWith(new[] { "Hdr", "AutoHdr", "AllDisplays" });
            ApplyLayout();
            AllDisplaysToggle.IsChecked = !mainOnly;
            ProjectionCombo.ItemsSource = Projections.Select(p => new Option { Label = p.Label, Value = p.Topology }).ToList();

            var sl = SdrSlider;
            sl.AddHandler(PointerPressedEvent, new Windows.UI.Xaml.Input.PointerEventHandler((s, e) => { dragging.Add(sl); UpdateThumb(sl); }), true);
            sl.AddHandler(PointerReleasedEvent, new Windows.UI.Xaml.Input.PointerEventHandler((s, e) => { dragging.Remove(sl); UpdateThumb(sl); }), true);
            sl.AddHandler(PointerCaptureLostEvent, new Windows.UI.Xaml.Input.PointerEventHandler((s, e) => { dragging.Remove(sl); UpdateThumb(sl); }), true);

            pollTimer.Tick += async (s, e) =>
            {
                pollCount++;
                await PollAsync(includeModes: pollCount % ModesPollEvery == 0);
            };
            Loaded += (s, e) =>
            {
                pageLoaded = true;
                Window.Current.VisibilityChanged += Window_VisibilityChanged;
                UpdatePolling();
            };
            Unloaded += (s, e) =>
            {
                pageLoaded = false;
                Window.Current.VisibilityChanged -= Window_VisibilityChanged;
                UpdatePolling();
            };
            // Safety net: if the pointer reaches the widget it is plainly visible, so make sure it is updating.
            PointerEntered += (s, e) => { if (pageLoaded && !pollTimer.IsEnabled) UpdatePolling(force: true); };
            // Any click on a widget whose helper has failed forces a fresh helper (handledEventsToo: buttons and
            // sliders mark their own pointer events handled, and we still want to see them).
            AddHandler(PointerPressedEvent, new Windows.UI.Xaml.Input.PointerEventHandler(async (s, e) =>
            {
                if (DisplayBridge.IsFaulted) await RecoverHelperAsync();
            }), true);
        }

        // ---- Polling only while the widget can be seen ----
        // Game Bar keeps this app running after you close it, so a timer that never stops would keep the app
        // and the helper working for nothing. The widget is "shown" while Game Bar is open, or while it is
        // pinned on screen with Game Bar closed; otherwise polling pauses and resumes the moment it is shown.

        private XboxGameBarWidget widget; // null when launched outside Game Bar
        private bool pageLoaded;

        private bool IsShown => pageLoaded && (widget != null ? widget.Visible : Window.Current.Visible);

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            widget = e.Parameter as XboxGameBarWidget;
            if (widget != null)
            {
                widget.VisibleChanged += Widget_VisibleChanged;
                // Shows the settings gear in the widget's Game Bar title bar; clicks open the panel below.
                widget.SettingsClicked += Widget_SettingsClicked;
                widget.SettingsSupported = true;
                // Game Bar remembers a minimum set at runtime (an earlier version raised it), so set the
                // manifest's value explicitly: room for the smallest row (32px dropdowns and slider) plus padding.
                try { widget.MinWindowSize = new Size(316, 56); } catch { }
            }
            else
            {
                StandaloneSettingsButton.Visibility = Visibility.Visible;
            }
            UpdatePolling();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            if (widget != null)
            {
                widget.VisibleChanged -= Widget_VisibleChanged;
                widget.SettingsClicked -= Widget_SettingsClicked;
            }
            base.OnNavigatedFrom(e);
        }

        private async void Widget_VisibleChanged(XboxGameBarWidget sender, object args)
        {
            // Raised off the UI thread.
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => UpdatePolling());
        }

        private void Window_VisibilityChanged(object sender, Windows.UI.Core.VisibilityChangedEventArgs e) => UpdatePolling();

        private async void UpdatePolling(bool force = false)
        {
            if (!force && !IsShown)
            {
                pollTimer.Stop();
                return;
            }
            if (pollTimer.IsEnabled) return;

            pollCount = 0;
            pollTimer.Start();
            if (DisplayBridge.IsFaulted)
            {
                await RecoverHelperAsync(); // left in a failed state while hidden: start fresh
                return;
            }
            await PollAsync(includeModes: true);
        }

        // One poll: displays, HDR, Auto HDR, projection and (when asked, or when another display was picked)
        // the mode list, in a single helper request. A poll asked for while one is running is queued and runs
        // right after, so no change is missed.
        private async Task PollAsync(bool includeModes)
        {
            if (snapshotting || changing > 0)
            {
                pollQueued = true;
                pollQueuedModes |= includeModes;
                return;
            }
            snapshotting = true;
            try
            {
                do
                {
                    pollQueued = false;
                    pollQueuedModes = false;
                    includeModes |= modesId == null || modesId != selectedId;
                    var snapshot = await DisplayBridge.GetSnapshotAsync(selectedId, includeModes);
                    Apply(snapshot);
                    includeModes = pollQueuedModes;
                }
                while (pollQueued && changing == 0);
            }
            finally
            {
                snapshotting = false;
            }
        }

        // ---- Recovering from a failed display helper ----
        // The bridge already restarts the helper and retries when a request fails. If it still can't get an
        // answer it marks itself faulted; the next click on the widget then forces a clean restart.

        private bool recovering;

        private async Task RecoverHelperAsync()
        {
            if (recovering) return;
            recovering = true;
            try
            {
                StatusText.Text = "Reconnecting display helper...";
                StatusText.Visibility = Visibility.Visible;
                await DisplayBridge.RecoverAsync();
                await PollAsync(includeModes: true);
            }
            finally
            {
                recovering = false;
            }
        }

        // Runs one change, then refreshes. Polls hold off while it runs.
        private async Task ChangeAsync(Func<Task<string>> change, bool includeModes = false)
        {
            changing++;
            string error;
            try
            {
                error = await change();
            }
            finally
            {
                changing--;
            }
            if (error != null)
            {
                actionError = error;
                actionErrorUntil = DateTime.UtcNow.AddMilliseconds(ActionErrorMs);
            }
            await PollAsync(includeModes);
        }

        // ---- Showing the state ----

        private void Apply(DisplaySnapshot snapshot)
        {
            updatingUi = true;
            try
            {
                if (snapshot.DisplaysError == null) ApplyDisplays(snapshot.Displays);
                else DisplayCombo.IsEnabled = HdrToggle.IsEnabled = SdrSlider.IsEnabled = false;

                AutoHdrToggle.IsEnabled = snapshot.AutoHdrError == null;
                if (snapshot.AutoHdrError == null) AutoHdrToggle.IsChecked = snapshot.AutoHdr;

                ApplyProjection(snapshot);

                if (snapshot.Modes != null && snapshot.ModesError == null)
                {
                    modesId = snapshot.ModesId;
                    modes = snapshot.Modes;
                    currentMode = snapshot.CurrentMode;
                    // Following the main display because the saved one is gone: remember that choice.
                    if (selectedId != modesId) selectedId = modesId;
                }
                else if (snapshot.ModesError != null)
                {
                    modesId = null;
                    modes = new List<DisplayMode>();
                }
                ApplyModes();
            }
            finally
            {
                updatingUi = false;
            }

            string error = DateTime.UtcNow < actionErrorUntil ? actionError : null;
            error = error ?? snapshot.DisplaysError ?? snapshot.ModesError ?? snapshot.AutoHdrError ?? snapshot.ProjectionError;
            StatusText.Text = error ?? string.Empty;
            StatusText.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ApplyDisplays(List<DisplayInfo> list)
        {
            displays = list;
            var selected = list.Find(d => d.Id == selectedId) ?? list.Find(d => d.IsPrimary) ?? list.FirstOrDefault();
            selectedId = selected?.Id;

            if (!DisplayCombo.IsDropDownOpen)
            {
                var current = DisplayCombo.ItemsSource as List<DisplayInfo>;
                if (current == null || !current.Select(d => d.Id + "|" + d.Name).SequenceEqual(list.Select(d => d.Id + "|" + d.Name)))
                {
                    DisplayCombo.ItemsSource = list;
                    current = list;
                }
                DisplayCombo.SelectedItem = current.Find(d => d.Id == selectedId);
                DisplayCombo.IsEnabled = list.Count > 1;
            }

            var main = list.Find(d => d.IsPrimary) ?? list.FirstOrDefault();

            // Game Bar keeps no stored scope: its "main monitor only" option just turns HDR off on the other
            // displays. So while HDR is on somewhere, read the scope from the displays themselves, which keeps
            // this tile and Game Bar's option in step whichever one changed it.
            if (changing == 0 && list.Count(d => d.HdrSupported) > 1 && list.Any(d => d.HdrSupported && d.HdrOn))
            {
                bool actual = !list.Any(d => d.HdrSupported && d.HdrOn && !ReferenceEquals(d, main));
                if (actual != mainOnly)
                {
                    mainOnly = actual;
                    SaveSetting(MainOnlySetting, mainOnly);
                }
            }
            AllDisplaysToggle.IsChecked = !mainOnly;

            // HDR follows any display while All Displays is on, and the main display while it is off.
            var scope = mainOnly ? (main != null ? new[] { main } : new DisplayInfo[0]) : list.ToArray();
            HdrToggle.IsEnabled = scope.Any(d => d.HdrSupported);
            HdrToggle.IsChecked = scope.Any(d => d.HdrSupported && d.HdrOn);

            // SDR brightness only does anything while the display is in HDR.
            bool sdrUsable = selected != null && selected.HdrOn && selected.SdrPercent >= 0;
            SdrSlider.IsEnabled = sdrUsable;
            SdrValue.Opacity = sdrUsable ? 1.0 : 0.4;
            if (selected != null && selected.SdrPercent >= 0 && !dragging.Contains(SdrSlider) && pendingSdr == null && !sendingSdr)
            {
                SdrSlider.Value = selected.SdrPercent;
                SdrValue.Text = selected.SdrPercent.ToString();
            }
            else if (selected == null || selected.SdrPercent < 0)
            {
                SdrValue.Text = "–";
            }

            var scales = selected != null && selected.ScalePercent >= 0
                ? selected.ScaleOptions.Select(p => new Option
                  {
                      Label = p == selected.ScaleRecommended ? p + "% (Recommended)" : p + "%",
                      Value = p
                  }).ToList()
                : new List<Option>();
            SetOptions(ScaleCombo, scales, o => (int)o.Value == selected.ScalePercent);
        }

        private void ApplyModes()
        {
            bool usable = modesId != null && modesId == selectedId && modes.Count > 0;

            var rates = usable
                ? modes.Where(m => m.Width == currentMode.Width && m.Height == currentMode.Height)
                       .Select(m => m.Frequency).Distinct().OrderByDescending(f => f)
                       .Select(f => new Option { Label = f + " Hz", Value = f }).ToList()
                : new List<Option>();
            SetOptions(RefreshCombo, rates, o => (int)o.Value == currentMode.Frequency);

            var sizes = usable
                ? modes.Select(m => (m.Width, m.Height)).Distinct()
                       .OrderByDescending(s => s.Width).ThenByDescending(s => s.Height)
                       .Select(s => new Option { Label = s.Width + " × " + s.Height, Value = s }).ToList()
                : new List<Option>();
            SetOptions(ResolutionCombo, sizes, o => ((ValueTuple<int, int>)o.Value).Equals((currentMode.Width, currentMode.Height)));
        }

        private void ApplyProjection(DisplaySnapshot snapshot)
        {
            if (ProjectionCombo.IsDropDownOpen) return;
            var items = (List<Option>)ProjectionCombo.ItemsSource;
            // With a single screen connected every mode looks the same, so there is nothing to choose.
            ProjectionCombo.IsEnabled = snapshot.ProjectionError == null && snapshot.Connected > 1;
            ProjectionCombo.SelectedItem = items.Find(o => (int)o.Value == snapshot.Topology);
        }

        // Replaces a dropdown's items only when they changed, and never while it is open.
        private static void SetOptions(ComboBox combo, List<Option> items, Func<Option, bool> isCurrent)
        {
            if (combo.IsDropDownOpen) return;
            var current = combo.ItemsSource as List<Option>;
            if (current == null || !current.Select(o => o.Label).SequenceEqual(items.Select(o => o.Label)))
            {
                combo.ItemsSource = items;
                current = items;
            }
            combo.SelectedItem = current.FirstOrDefault(isCurrent);
            combo.IsEnabled = current.Count > 1;
        }

        // ---- Changes ----

        private async void DisplayCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (updatingUi || !(DisplayCombo.SelectedItem is DisplayInfo chosen) || chosen.Id == selectedId) return;
            selectedId = chosen.Id;
            SaveSetting(SelectedDisplaySetting, selectedId);
            await PollAsync(includeModes: true);
        }

        private async void HdrToggle_Click(object sender, RoutedEventArgs e)
        {
            bool on = HdrToggle.IsChecked == true;
            await ChangeAsync(() => DisplayBridge.SetHdrAsync(on, mainOnly));
        }

        private async void AutoHdrToggle_Click(object sender, RoutedEventArgs e)
        {
            bool on = AutoHdrToggle.IsChecked == true;
            await ChangeAsync(() => DisplayBridge.SetAutoHdrAsync(on));
        }

        // Switching scope while HDR is on applies it straight away: All Displays on turns every HDR display
        // on, off turns the displays other than the main one off.
        private async void AllDisplaysToggle_Click(object sender, RoutedEventArgs e)
        {
            mainOnly = AllDisplaysToggle.IsChecked != true;
            SaveSetting(MainOnlySetting, mainOnly);
            if (displays.Any(d => d.HdrOn))
            {
                await ChangeAsync(() => DisplayBridge.SetHdrAsync(true, mainOnly));
            }
            else
            {
                await PollAsync(includeModes: false);
            }
        }

        private async void RefreshCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (updatingUi || !(RefreshCombo.SelectedItem is Option chosen) || selectedId == null) return;
            var mode = new DisplayMode { Width = currentMode.Width, Height = currentMode.Height, Frequency = (int)chosen.Value };
            if (mode.Frequency == currentMode.Frequency) return;
            string id = selectedId;
            await ChangeAsync(() => DisplayBridge.SetModeAsync(id, mode), includeModes: true);
        }

        // A new resolution keeps the current refresh rate when it can, otherwise takes the highest it offers.
        private async void ResolutionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (updatingUi || !(ResolutionCombo.SelectedItem is Option chosen) || selectedId == null) return;
            var (width, height) = ((int, int))chosen.Value;
            if (width == currentMode.Width && height == currentMode.Height) return;

            var rates = modes.Where(m => m.Width == width && m.Height == height).Select(m => m.Frequency).ToList();
            if (rates.Count == 0) return;
            int frequency = rates.Contains(currentMode.Frequency) ? currentMode.Frequency : rates.Max();
            var mode = new DisplayMode { Width = width, Height = height, Frequency = frequency };
            string id = selectedId;
            await ChangeAsync(() => DisplayBridge.SetModeAsync(id, mode), includeModes: true);
        }

        private async void ScaleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (updatingUi || !(ScaleCombo.SelectedItem is Option chosen) || selectedId == null) return;
            int percent = (int)chosen.Value;
            if (displays.Find(d => d.Id == selectedId)?.ScalePercent == percent) return;
            string id = selectedId;
            await ChangeAsync(() => DisplayBridge.SetScaleAsync(id, percent));
        }

        private async void ProjectionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (updatingUi || !(ProjectionCombo.SelectedItem is Option chosen)) return;
            int topology = (int)chosen.Value;
            await ChangeAsync(() => DisplayBridge.SetProjectionAsync(topology), includeModes: true);
        }

        // ---- SDR brightness slider ----

        private void SdrSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (updatingUi) return;
            SdrValue.Text = ((int)e.NewValue).ToString();
            QueueSdr((int)e.NewValue);
        }

        // While dragging, only the newest value matters: send one request at a time, always the latest.
        private async void QueueSdr(int percent)
        {
            pendingSdr = percent;
            if (sendingSdr || selectedId == null) return;
            sendingSdr = true;
            try
            {
                while (pendingSdr is int next)
                {
                    pendingSdr = null;
                    string error = await DisplayBridge.SetSdrAsync(selectedId, next);
                    if (error != null)
                    {
                        actionError = error;
                        actionErrorUntil = DateTime.UtcNow.AddMilliseconds(ActionErrorMs);
                    }
                }
            }
            finally
            {
                sendingSdr = false;
            }
        }

        // The thumb shows on hover, while dragging, or with keyboard focus, and stays hidden otherwise.
        private void UpdateThumb(Slider slider)
        {
            bool show = hovered.Contains(slider) || dragging.Contains(slider) || slider.FocusState == FocusState.Keyboard;
            slider.Tag = show ? 1.0 : 0.0;
        }

        private static Slider SliderOf(object host) => (Slider)((Grid)host).Children[0];

        private void SliderHost_PointerEntered(object sender, Windows.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            var slider = SliderOf(sender);
            hovered.Add(slider);
            UpdateThumb(slider);
        }

        private void SliderHost_PointerExited(object sender, Windows.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            var slider = SliderOf(sender);
            hovered.Remove(slider);
            UpdateThumb(slider);
        }

        private void Slider_FocusChanged(object sender, RoutedEventArgs e) => UpdateThumb((Slider)sender);

        // ---- Choosing what the widget shows ----

        private readonly HashSet<string> hidden;

        private HashSet<string> pendingHidden; // the choices in the open settings panel, applied on Done

        private async void Widget_SettingsClicked(XboxGameBarWidget sender, object args)
        {
            // Raised off the UI thread. The gear opens the panel, or closes it the same way Done does.
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                if (SettingsPanel.Visibility == Visibility.Visible) ApplySettings();
                else ShowSettings(true);
            });
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e) => ShowSettings(true);

        private void SettingsDone_Click(object sender, RoutedEventArgs e) => ApplySettings();

        // Closes the panel and applies the choices, then sizes the window to the controls now shown.
        private void ApplySettings()
        {
            ShowSettings(false);
            if (pendingHidden != null && !pendingHidden.SetEquals(hidden))
            {
                hidden.Clear();
                hidden.UnionWith(pendingHidden);
                SaveSetting(HiddenSetting, string.Join("|", hidden));
                ApplyLayout();
            }
            FitHeight(); // always: the menu was sized for itself while open
        }

        private void ShowSettings(bool show)
        {
            if (show)
            {
                pendingHidden = new HashSet<string>(hidden);
                foreach (var box in new[] { ShowDisplay, ShowHdrControls, ShowSdr, ShowResolution, ShowRefresh, ShowScale, ShowProjection })
                {
                    box.IsChecked = !hidden.Contains((string)box.Tag);
                }
            }
            SettingsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show) FitSettingsHeight();
        }

        private void ShowOption_Click(object sender, RoutedEventArgs e)
        {
            var box = (CheckBox)sender;
            if (box.IsChecked == true) pendingHidden.Remove((string)box.Tag);
            else pendingHidden.Add((string)box.Tag);
        }

        // Shows the chosen controls. The first shown row sits at the top, dropdowns stack 8px apart and
        // everything else gets 12px.
        private void ApplyLayout()
        {
            bool Shown(string key) => !hidden.Contains(key);

            var rows = new[]
            {
                (Shown: Shown("Display"), Dropdown: true, Elements: new FrameworkElement[] { DisplayLabel, DisplayCombo }),
                (Shown: Shown("HdrControls"), Dropdown: false, Elements: new FrameworkElement[] { HdrToggle, AutoHdrToggle, AllDisplaysToggle }),
                (Shown: Shown("Sdr"), Dropdown: false, Elements: new FrameworkElement[] { SdrLabel, SdrRow }),
                (Shown: Shown("Resolution"), Dropdown: true, Elements: new FrameworkElement[] { ResolutionLabel, ResolutionCombo }),
                (Shown: Shown("Refresh"), Dropdown: true, Elements: new FrameworkElement[] { RefreshLabel, RefreshCombo }),
                (Shown: Shown("Scale"), Dropdown: true, Elements: new FrameworkElement[] { ScaleLabel, ScaleCombo }),
                (Shown: Shown("Projection"), Dropdown: true, Elements: new FrameworkElement[] { ProjectionLabel, ProjectionCombo }),
            };

            bool first = true, previousDropdown = false;
            foreach (var row in rows)
            {
                foreach (var element in row.Elements)
                {
                    element.Visibility = row.Shown ? Visibility.Visible : Visibility.Collapsed;
                }
                if (!row.Shown) continue;

                double top = first ? 0 : previousDropdown && row.Dropdown ? 8 : 12;
                foreach (var element in row.Elements) element.Margin = new Thickness(0, top, 0, 0);
                first = false;
                previousDropdown = row.Dropdown;
            }
            EmptyHint.Visibility = first ? Visibility.Visible : Visibility.Collapsed;
        }

        // Resizes the widget so its height is exactly what the shown controls need (width unchanged).
        // The status line is left out: it comes and goes, and the page scrolls for it.
        private void FitHeight()
        {
            const double PagePadding = 24; // the ScrollViewer's top and bottom padding
            ContentGrid.Measure(new Size(Math.Max(0, ContentGrid.ActualWidth), double.PositiveInfinity));
            double height = ContentGrid.DesiredSize.Height + PagePadding;
            if (StatusText.Visibility == Visibility.Visible)
            {
                height -= StatusText.DesiredSize.Height + StatusText.Margin.Top;
            }
            ResizeHeight(height);
        }

        // Resizes the widget so the whole settings menu, Done included, shows without scrolling.
        private void FitSettingsHeight()
        {
            const double ListTopPadding = 12; // the list's ScrollViewer has no bottom padding
            SettingsList.Measure(new Size(Math.Max(0, ContentGrid.ActualWidth), double.PositiveInfinity));
            SettingsDoneButton.Measure(new Size(Math.Max(0, ContentGrid.ActualWidth), double.PositiveInfinity));
            var done = SettingsDoneButton.Margin;
            ResizeHeight(ListTopPadding + SettingsList.DesiredSize.Height + done.Top + SettingsDoneButton.DesiredSize.Height + done.Bottom);
        }

        private async void ResizeHeight(double height)
        {
            if (widget == null) return; // outside Game Bar there is nothing to size
            try
            {
                await widget.TryResizeWindowAsync(new Size(widget.WindowBounds.Width, Math.Ceiling(height)));
            }
            catch
            {
                // Game Bar may refuse while it is closing; the size just stays as it was.
            }
        }

        // ---- Settings ----

        private static object LoadSetting(string name)
        {
            try
            {
                return ApplicationData.Current.LocalSettings.Values[name];
            }
            catch
            {
                return null;
            }
        }

        private static void SaveSetting(string name, object value)
        {
            try
            {
                ApplicationData.Current.LocalSettings.Values[name] = value;
            }
            catch
            {
                // The choice still applies for this session if settings can't be written.
            }
        }
    }
}
