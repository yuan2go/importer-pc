using Ipc.Presentation.Wpf;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Security.Cryptography;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Platform;
using Microsoft.Win32;

namespace Ipc.Application.Sportmaster.Desktop;

// Bounded visual pages over Application-owned, persistent cursor queries. No
// device connection, source mode, request or diagnostic database is owned by UI.
internal sealed class StationDebugEvidenceControl : UserControl
{
    readonly SupplyStationViewModel vm;
    readonly Func<string, Task> settings, details;
    readonly ICameraInspection? api;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(750) };
    readonly TextBlock state = Label(UiText.Get("Evidence.Loading")), feedback = Label(""), coverage = Label(""), caption = Label(UiText.Get("Evidence.Select")), result = Label(""), identity = Label("");
    readonly Border banner = new() { Padding = new(12, 8, 12, 8), CornerRadius = new(6) };
    readonly Button left = Button(UiText.Get("Evidence.Left")), right = Button(UiText.Get("Evidence.Right"));
    readonly Button older = Button(UiText.Get("Evidence.Older")), newer = Button(UiText.Get("Evidence.Newer")), latest = Button(UiText.Get("Evidence.Latest")), record = Button(UiText.Get("Evidence.Job")), saveImage = Button(UiText.Get("Evidence.ExportImage")), saveSession = Button(UiText.Get("Evidence.ExportSession")), purge = Button(UiText.Get("Evidence.Purge"));
    readonly TextBox sessionId = new() { MaxLength = 64, MinWidth = 220 };
    readonly CheckBox overlay = new() { Content = UiText.Get("Evidence.Overlay"), IsChecked = true }, follow = new() { Content = UiText.Get("Evidence.Follow"), IsChecked = true };
    readonly ComboBox sessions = new() { MinWidth = 220, MaxWidth = 520, DisplayMemberPath = "Label" }, symbols = new() { MinWidth = 160, DisplayMemberPath = nameof(RecognitionSymbol.Text) };
    internal sealed class Rows : ObservableCollection<Row>
    {
        public void Replace(Row[] next)
        {
            Items.Clear();
            foreach (var row in next) Items.Add(row);
            OnPropertyChanged(new(nameof(Count)));
            OnPropertyChanged(new("Item[]"));
            OnCollectionChanged(new(NotifyCollectionChangedAction.Reset));
        }
    }

    readonly Rows businessRows = [], frameRows = [];
    bool replacing;
    long? frameHighWater;
    readonly Button saveReader = Button(UiText.Get("Evidence.ExportReader"));
    BitmapSource? preview, fullSize;
    internal sealed class PreviewSelection
    {
        public long Generation { get; private set; }
        public long Change() => ++Generation;
        public bool Current(long version) => version == Generation;
    }
    readonly PreviewSelection previewSelection = new();
    long selectionGeneration => previewSelection.Generation;
    readonly ListBox business = List(), frames = List();
    readonly TabControl tabs = new();
    readonly TextBox inputEvidence = ReadOnly(), requestEvidence = ReadOnly(), sample = new() { AcceptsReturn = true, Height = 72, MaxLength = 16384, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    readonly TextBlock sampleResult = Label(UiText.Get("Evidence.TestHint"));
    readonly Expander simulation = new() { Header = UiText.Get("Evidence.Simulate"), Margin = new(0, 8, 0, 8), Visibility = Visibility.Collapsed };
    readonly TextBox simulationCode = new() { MaxLength = 256, MinWidth = 200 };
    readonly Button emit = Button(UiText.Get("Evidence.Emit")), pause = Button(UiText.Get("Evidence.Pause"));
    readonly Image image = new() { Stretch = Stretch.Fill };
    readonly Canvas marks = new() { IsHitTestVisible = false, ClipToBounds = true };
    readonly Grid imageLayer = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, ClipToBounds = true };
    readonly ScrollViewer viewport = new() { Height = 270, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    readonly TextBlock zoomText = Label(UiText.Get("Evidence.Fit"));
    CancellationTokenSource? lifetime, selectionCancellation;
    CameraInspectionStatus? status;
    CameraOriginalImage? original;
    CameraFrameMetadata? selectedFrame;
    Row? selection;
    string position = "left", viewedSession = "", lastSessionState = "";
    bool active, polling, busy, selecting, fit = true, businessInitialized, framesInitialized, historical, historicalSession;
    long generation, commandGeneration, businessCursor, frameCursor, detailRevision = -1;
    int watchOffset;
    double scale = 1;
    SupplyStationPositionViewModel Position => position == "left" ? vm.Left : vm.Right;
    ListBox CurrentList => tabs.SelectedIndex == 0 ? business : frames;
    Rows CurrentRows => tabs.SelectedIndex == 0 ? businessRows : frameRows;
    internal sealed class Row : INotifyPropertyChanged
    {
        public CameraBusinessRow? Business { get; init; }
        public CameraFrameMetadata? Frame { get; init; }
        public long Sequence => Business?.Sequence ?? Frame!.Sequence;
        public string Key => Business?.ObservationId ?? Frame!.Id;
        public bool Matches(CameraFrameMetadata candidate) => Frame is { } frame
            ? candidate.Id == frame.Id && candidate.SessionId == frame.SessionId && candidate.DeviceId == frame.DeviceId
            : Business is { } input && candidate.ObservationId == input.ObservationId && candidate.DeviceId == input.DeviceId &&
                candidate.Epoch == input.Epoch && candidate.SourceEventId == input.SourceEventId;
        public string? LinkedOperation { get; set; }
        public string? OperationId => LinkedOperation ?? Business?.OperationId ?? Frame?.OperationId;
        CameraOperationStatus? operation;
        public CameraOperationStatus? Operation { get => operation; set { if (operation == value) return; operation = value; PropertyChanged?.Invoke(this, new(nameof(Label))); } }
        public string Label => (Business?.ObservedAt ?? Frame!.CapturedAt).ToLocalTime().ToString("HH:mm:ss.fff") + "  ·  " +
            Short(Business?.SelectedCode ?? Business?.Candidates.FirstOrDefault() ?? Frame?.Symbols.FirstOrDefault()?.Text ?? UiText.Get("Evidence.NoCode"), 80) + "  ·  " +
            (Business is { } b ? InputText(b.Outcome) : Frame?.IsolatedSessionId is null ? UiText.Get("Evidence.Linked") : UiText.Get("Evidence.Historical")) +
            (Operation is { } op ? "  ·  " + ResultText(op) : OperationId is null ? "" : UiText.Get("Evidence.Waiting"));
        public event PropertyChangedEventHandler? PropertyChanged;
    }
    sealed record SessionChoice(string Id, string Label);

    public StationDebugEvidenceControl(SupplyStationViewModel vm, Func<string, Task> settings, Func<string, Task> details)
    {
        viewport.SetResourceReference(BackgroundProperty, "VideoCanvas");
        this.vm = vm; this.settings = settings; this.details = details; api = vm.Application as ICameraInspection;
        Resources.MergedDictionaries.Add(new() { Source = new Uri("/Ipc.Application.ParcelFlow.Desktop;component/ParameterSettingsTheme.xaml", UriKind.Relative) });
        FontFamily = UiTypography.Interface; FontSize = UiTypography.Body; FontWeight = FontWeights.Normal; SetResourceReference(ForegroundProperty, "Ink"); SetResourceReference(BackgroundProperty, "Surface");
        var root = new DockPanel(); var header = new StackPanel { Margin = new(24, 14, 24, 8) };
        header.Children.Add(new TextBlock { Text = UiText.Get("Evidence.Heading"), FontSize = UiTypography.PageTitle, FontWeight = UiTypography.Emphasis }); banner.Child = state; header.Children.Add(banner);
        var actions = Wrap(left, right); header.Children.Add(actions); header.Children.Add(new ScrollViewer { Content = feedback, MaxHeight = 76, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }); DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
        left.Click += (_, _) => SelectPosition("left"); right.Click += (_, _) => SelectPosition("right");
        var body = new StackPanel { Margin = new(24, 0, 24, 16) };
        var parameter = Button(UiText.Get("Evidence.Parameters")); parameter.Click += (_, _) => UiAsyncGuard.Run(() => Run(_ => settings(Position.ReaderId)), "StationDebugEvidenceControl.parameter.Click"); body.Children.Add(Wrap(parameter, identity));
        var workspace = new WrapPanel(); var visual = new StackPanel { Margin = new(0, 0, 20, 0) }; var records = new StackPanel(); workspace.Children.Add(visual); workspace.Children.Add(records);
        workspace.SizeChanged += (_, _) => { var split = workspace.ActualWidth >= 760; visual.Width = Math.Max(240, split ? workspace.ActualWidth * .48 - 20 : workspace.ActualWidth - 20); records.Width = Math.Max(240, split ? workspace.ActualWidth * .52 : workspace.ActualWidth); };
        imageLayer.Children.Add(image); imageLayer.Children.Add(marks); viewport.Content = imageLayer; visual.Children.Add(Title(UiText.Get("Evidence.Original"))); visual.Children.Add(viewport); visual.Children.Add(caption);
        var fitButton = Button(UiText.Get("Evidence.Fit")); var actual = Button("1:1"); var less = Button("−"); var more = Button("＋");
        fitButton.Click += (_, _) => { fit = true; ApplyZoom(); }; actual.Click += (_, _) => { fit = false; scale = 1 / VisualTreeHelper.GetDpi(viewport).DpiScaleX; ApplyZoom(); }; less.Click += (_, _) => Zoom(.8); more.Click += (_, _) => Zoom(1.25);
        visual.Children.Add(Wrap(fitButton, actual, less, more, zoomText, overlay)); visual.Children.Add(symbols); visual.Children.Add(saveImage);
        overlay.Checked += (_, _) => RenderMarks(); overlay.Unchecked += (_, _) => RenderMarks(); symbols.SelectionChanged += (_, _) => RenderMarks(); viewport.SizeChanged += (_, _) => { if (fit) ApplyZoom(); };
        viewport.PreviewMouseWheel += (_, e) => { if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) { Zoom(e.Delta > 0 ? 1.25 : .8); e.Handled = true; } };
        saveImage.Click += (_, _) => UiAsyncGuard.Run(() => Run(async t =>
        {
            if (selectedFrame is not { } frame) throw new InvalidOperationException(UiText.Get("Evidence.PickImage"));
            var dialog = new SaveFileDialog { Title = UiText.Get("Evidence.ImageTitle"), Filter = UiText.Get("Evidence.Png"), InitialDirectory = "D:\\", FileName = frame.Id + ".png", OverwritePrompt = false };
            if (dialog.ShowDialog(Window.GetWindow(this)) == true) { var value = await Api.ExportCameraOriginalAsync(frame.Id, dialog.FileName, t); Say(UiText.Get("Evidence.Saved") + dialog.FileName); }
        }), "StationDebugEvidenceControl.saveImage.Click");
        business.ItemsSource = businessRows; frames.ItemsSource = frameRows; tabs.Items.Add(new TabItem { Header = UiText.Get("Evidence.Scans"), Content = business }); tabs.Items.Add(new TabItem { Header = UiText.Get("Evidence.Frames"), Content = frames }); tabs.SelectedIndex = 0;
        tabs.SelectionChanged += (_, e) => UiAsyncGuard.Run(async () => { if (!ReferenceEquals(e.Source, tabs)) return; generation++; historical = false; ClearSelection(); business.SelectedItem = frames.SelectedItem = null; await PollAsync(); }, "StationDebugEvidenceControl.tabs.SelectionChanged");
        business.SelectionChanged += (_, _) => UiAsyncGuard.Run(() => SelectRow(business.SelectedItem as Row), "StationDebugEvidenceControl.business.SelectionChanged"); frames.SelectionChanged += (_, _) => UiAsyncGuard.Run(() => SelectRow(frames.SelectedItem as Row), "StationDebugEvidenceControl.frames.SelectionChanged");
        records.Children.Add(Title(UiText.Get("Evidence.Results"))); records.Children.Add(tabs); records.Children.Add(coverage); records.Children.Add(Wrap(older, newer, latest, follow, pause)); records.Children.Add(result); records.Children.Add(record);
        pause.Click += (_, _) => { follow.IsChecked = follow.IsChecked != true; pause.Content = follow.IsChecked == true ? UiText.Get("Evidence.Pause") : UiText.Get("Evidence.Resume"); };
        older.Click += (_, _) => UiAsyncGuard.Run(() => Page(true), "StationDebugEvidenceControl.older.Click"); newer.Click += (_, _) => UiAsyncGuard.Run(() => Page(false), "StationDebugEvidenceControl.newer.Click"); latest.Click += (_, _) => UiAsyncGuard.Run(async () =>
        {
            ChangeSession("");
            historicalSession = false;
            lastSessionState = "";
            follow.IsChecked = true;
            businessInitialized = false;
            await PollAsync();
        }, "StationDebugEvidenceControl.latest.Click");
        record.Click += (_, _) => UiAsyncGuard.Run(() => Run(_ => selection?.OperationId is { } id ? details(id) : Task.CompletedTask), "StationDebugEvidenceControl.record.Click");
        var originals = new TabControl(); originals.Items.Add(new TabItem { Header = UiText.Get("Evidence.Input"), Content = inputEvidence }); originals.Items.Add(new TabItem { Header = UiText.Get("Evidence.Response"), Content = requestEvidence });
        records.Children.Add(new Expander { Header = UiText.Get("Evidence.Details"), Content = originals }); body.Children.Add(workspace);
        sessions.SelectionChanged += (_, _) => { if (sessions.SelectedItem is SessionChoice item && item.Id != viewedSession) ChangeSession(item.Id); };
        var loadSession = Button(UiText.Get("Evidence.ReadId")); loadSession.Click += (_, _) => UiAsyncGuard.Run(async () => { ChangeSession(sessionId.Text.Trim()); tabs.SelectedIndex = 1; await PollAsync(); }, "StationDebugEvidenceControl.loadSession.Click");
        body.Children.Add(new Expander { Header = UiText.Get("Evidence.Sessions"), Content = Wrap(sessions, sessionId, loadSession, saveReader, saveSession, purge), Margin = new(0, 8, 0, 8) });
        saveSession.Click += (_, _) => ExportSession(null);
        saveReader.Click += (_, _) => { if (frameHighWater is { } upper) ExportSession(upper); };
        void ExportSession(long? scope) => UiAsyncGuard.Run(() => Run(async t =>
        {
            var id = viewedSession.Length == 0 ? status?.SessionId : viewedSession;
            if (id is null) throw new InvalidOperationException(UiText.Get("Evidence.Choose"));
            var device = Position.ReaderId;
            var dialog = new SaveFileDialog
            {
                Title = UiText.Get(scope.HasValue ? "Evidence.ExportReader" : "Evidence.ExportTitle"),
                Filter = UiText.Get("Evidence.Zip"), InitialDirectory = @"D:\",
                FileName = "camera-inspection-" + id + (scope.HasValue ? "-" + position : "") + ".zip",
                OverwritePrompt = false
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true || !PublishCommand) return;
            var value = scope is { } upper
                ? await Api.ExportCameraReaderAsync(id, device, upper, dialog.FileName, t)
                : await Api.ExportCameraInspectionAsync(id, dialog.FileName, t);
            Say(UiText.Format("Evidence.Exported", value.Frames) +
                (value.MissingImages > 0 ? UiText.Format("Evidence.Missing", value.MissingImages) : ""));
        }), "StationDebugEvidenceControl.ExportSession");
        purge.Click += (_, _) => UiAsyncGuard.Run(() => Run(async t =>
        {
            if (viewedSession.Length == 0) throw new InvalidOperationException(UiText.Get("Evidence.SelectClosed"));
            if (MessageBox.Show(Window.GetWindow(this), UiText.Get("Evidence.ConfirmClear"), UiText.Get("Evidence.ClearTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            await Api.PurgeCameraInspectionAsync(viewedSession, HistoryMaintenanceReason, t);
            if (!PublishCommand) return;
            Say(UiText.Get("Evidence.Cleared"));
            ChangeSession("");
            lastSessionState = "";
        }), "StationDebugEvidenceControl.purge.Click");
        var test = Button(UiText.Get("Evidence.Test")); var local = new StackPanel(); local.Children.Add(sample); local.Children.Add(test); local.Children.Add(sampleResult);
        sample.TextChanged += (_, _) => sampleResult.Text = UiText.Get("Evidence.Edited");
        test.Click += (_, _) => UiAsyncGuard.Run(() => Run(async t =>
        {
            if (!vm.Fresh || vm.Snapshot is not { } snapshot) throw new InvalidOperationException(UiText.Get("Evidence.WaitRules")); var text = sample.Text; var policy = snapshot.Configuration.Effective.BarcodeFilter;
            // Null is the production strict raw-candidate policy, not an empty filter.
            // Preserve empty lines/repeats; consume only line delimiters, never trim code content.
            var candidates = text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
            var value = await Task.Run(() => vm.Application.TestBarcodeFilterAsync(policy, candidates), t);
            if (PublishCommand && sample.Text == text && vm.Snapshot?.Configuration.Effective.BarcodeFilter == policy) sampleResult.Text = value.Detail + UiText.Get("Evidence.Selected") + (value.SelectedCode ?? UiText.Get("Evidence.None")) + UiText.Get("Evidence.Matches") + value.Matches;
        }), "StationDebugEvidenceControl.test.Click");
        body.Children.Add(new Expander { Header = UiText.Get("Evidence.Local"), Content = local });
        var synthetic = new StackPanel(); synthetic.Children.Add(Label(UiText.Get("Debug.SimulateBarcodeHelp"))); synthetic.Children.Add(simulationCode); synthetic.Children.Add(emit); simulation.Content = synthetic; body.Children.Add(simulation);
        emit.Click += (_, _) => UiAsyncGuard.Run(() => Run(async _ =>
        {
            if (!vm.Fresh || vm.Snapshot?.Configuration.Effective.Mode != RunMode.Simulation) throw new InvalidOperationException(UiText.Get("Evidence.NoSimulation"));
            var p = Position; p.ParcelCode = simulationCode.Text; p.NewParcel(); await vm.EmitPositionAsync(p);
        }), "StationDebugEvidenceControl.emit.Click");
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }); Content = root;
        timer.Tick += (_, _) => UiAsyncGuard.Run(() => PollAsync(), "StationDebugEvidenceControl.timer.Tick"); Loaded += (_, _) => UiAsyncGuard.Run(async () => { active = true; lifetime = new(); timer.Start(); await PollAsync(); }, "StationDebugEvidenceControl.Loaded"); Unloaded += (_, _) => Deactivate(false); SelectPosition("left");
    }
    ICameraInspection Api => api ?? throw new InvalidOperationException(UiText.Get("Evidence.Unavailable"));
    static string HistoryMaintenanceReason => UiText.Get("Evidence.Reason");
    bool PublishCommand => active && vm.IsManagementMode && generation == commandGeneration;
    void Say(string text) { if (PublishCommand) feedback.Text = text; }
    async Task Run(Func<CancellationToken, Task> action)
    {
        if (!active || busy) return; busy = true; commandGeneration = generation; SetButtons();
        var ownership = lifetime!; var token = ownership.Token;
        try { await vm.RequireManagementModeAsync(); if (!PublishCommand || !ReferenceEquals(ownership, lifetime) || token.IsCancellationRequested) return; await action(token); }
        catch (OperationCanceledException) { Say(UiText.Get("Evidence.Cancelled")); }
        catch (Exception error) { Say(UiText.Get("Evidence.Failed") + error.Message + UiText.Get("Evidence.Check")); }
        finally { busy = false; if (active) { SetButtons(); await PollAsync(); } }
    }
    public void Revoke() => Deactivate(true);
    void ClearSelection()
    {
        previewSelection.Change();
        selectionCancellation?.Cancel();
        selectionCancellation?.Dispose();
        selectionCancellation = null;
        selection = null;
        CurrentList.SelectedItem = null;
        ClearImage();
        inputEvidence.Clear();
        requestEvidence.Clear();
        result.Text = coverage.Text = "";
    }
    void Deactivate(bool clear)
    {
        active = false; historical = false; generation++; timer.Stop(); lifetime?.Cancel(); lifetime?.Dispose(); lifetime = null;
        ClearSelection();
        if (clear) { status = null; lastSessionState = ""; businessInitialized = framesInitialized = false; businessCursor = frameCursor = 0; businessRows.Clear(); frameRows.Clear(); frameHighWater = null; sample.Clear(); simulationCode.Clear(); sessionId.Clear(); viewedSession = ""; sessions.ItemsSource = null; state.Text = UiText.Get("Evidence.SignedOut"); feedback.Text = result.Text = sampleResult.Text = identity.Text = ""; }
    }
    public void SelectPosition(string value)
    {
        position = value; generation++; ClearSelection(); businessInitialized = framesInitialized = false; businessCursor = frameCursor = 0; historical = false;
        businessRows.Clear(); frameRows.Clear(); frameHighWater = null;
        left.SetResourceReference(StyleProperty, value == "left" ? "ParameterPrimaryAction" : "ParameterAction"); right.SetResourceReference(StyleProperty, value == "right" ? "ParameterPrimaryAction" : "ParameterAction");
    }
    void ChangeSession(string id)
    {
        generation++;
        historicalSession = true;
        historical = false;
        ClearSelection();
        viewedSession = id;
        sessionId.Text = id;
        framesInitialized = false;
        frameCursor = 0;
        frameRows.Clear();
        frameHighWater = null;
    }
    void SetButtons()
    {
        var ready = active && vm.IsManagementMode && api is not null && !busy;
        emit.IsEnabled = ready && vm.Fresh && Position.CanAdmit && vm.Snapshot?.Configuration.Effective.Mode == RunMode.Simulation;
        saveImage.IsEnabled = ready && selectedFrame?.ImageAvailable == true; saveReader.IsEnabled = ready && viewedSession.Length != 0 && frameHighWater.HasValue;
        saveSession.IsEnabled = ready && (viewedSession.Length != 0 || status?.SessionId is not null); purge.IsEnabled = ready && viewedSession.Length != 0; record.IsEnabled = ready && selection?.OperationId is not null;
    }
    bool Current(long version) => active && generation == version && vm.IsManagementMode;
    bool Selected(long version) => active && previewSelection.Current(version) && vm.IsManagementMode;
    internal async Task PollAsync()
    {
        if (!active || polling) return; if (!vm.IsManagementMode) { Revoke(); return; }
        polling = true; var version = generation; var t = lifetime!.Token;
        var selectionVersion = selectionGeneration;
        try
        {
            var current = await Api.CameraInspectionStatusAsync(t); if (!Current(version)) return; status = current;
            banner.SetResourceReference(Border.BackgroundProperty, "Soft");
            state.Text = (current.State == "Active" ? (current.BusinessFenced ? UiText.Get("Evidence.PausedCapture") : UiText.Get("Evidence.Active")) : UiText.Get("Evidence.Records") + SessionText(current.State)) +
                UiText.Format("Evidence.Status", current.Detail, current.Frames, current.ImageBytes / 1048576d) + (current.EvictedImages > 0 ? UiText.Format("Evidence.Evicted", current.EvictedImages) : "") +
                (current.MissingFrames > 0 ? UiText.Format("Evidence.Lost", current.MissingFrames) : "") + (current.ExpiresAt is { } expires ? " · " + expires.ToLocalTime().ToString("HH:mm") + UiText.Get("Evidence.Expires") : "");
            identity.Text = (position == "left" ? vm.LeftConnectionDiagnosis : vm.RightConnectionDiagnosis) + "  ·  " + Position.CameraAddress + "  ·  " + Position.ReaderIdentity;
            simulation.Visibility = vm.Snapshot?.Configuration.Effective.Mode == RunMode.Simulation ? Visibility.Visible : Visibility.Collapsed;
            var stateKey = current.SessionId + ":" + current.State;
            if (stateKey != lastSessionState)
            {
                var items = await Api.ListCameraInspectionSessionsAsync(t); if (!Current(version)) return; lastSessionState = stateKey; var chosen = viewedSession; var choices = items.Select(x => new SessionChoice(x.Id,
                    UiText.Format("Evidence.SessionLabel", x.Id[..Math.Min(12, x.Id.Length)], SessionText(x.State), x.Frames))).ToArray();
                sessions.ItemsSource = choices;
                sessions.SelectedItem = choices.FirstOrDefault(x => x.Id == chosen);
                if (!historicalSession && current.SessionId is { } id && viewedSession != id)
                { viewedSession = id; sessionId.Text = id; framesInitialized = false; frameCursor = 0; frameRows.Clear(); frameHighWater = null; if (tabs.SelectedIndex == 1) ClearSelection(); }
            }
            if (!historical)
            {
                if (tabs.SelectedIndex == 0)
                {
                    var page = await Api.ReadCameraBusinessAsync(Position.ReaderId, businessCursor, businessInitialized ? null : long.MaxValue, 200, t); if (!Current(version)) return;
                    if (!await MergeAsync(page.Rows.Select(x => new Row { Business = x }), !businessInitialized, version, t)) return;
                    businessCursor = businessInitialized ? page.Cursor : page.HighWater; businessInitialized = true;
                    Coverage(page.MatchingCount, page.HasMore);
                }
                else if (viewedSession.Length != 0)
                {
                    var page = await Api.ReadCameraFramesAsync(viewedSession, Position.ReaderId, frameCursor, framesInitialized ? null : long.MaxValue, 200, t); if (!Current(version)) return;
                    if (!await MergeAsync(page.Rows.Select(x => new Row { Frame = x }), !framesInitialized, version, t)) return;
                    frameHighWater = page.HighWater;
                    frameCursor = framesInitialized ? page.Cursor : page.HighWater; framesInitialized = true;
                    Coverage(page.MatchingCount, page.HasMore);
                }
            }
            var allWatched = businessRows.Concat(frameRows).Select(x => x.OperationId).OfType<string>().Distinct().ToArray();
            var watched = allWatched.Skip(watchOffset).Concat(allWatched.Take(watchOffset)).Take(63)
                .Prepend(selection?.OperationId ?? "").Where(x => x.Length != 0).Distinct().Take(64).ToArray();
            watchOffset = allWatched.Length == 0 ? 0 : (watchOffset + 63) % allWatched.Length;
            if (watched.Length != 0)
            {
                var ops = await Api.ReadCameraOperationsAsync(watched, t); if (!Current(version)) return; var map = ops.ToDictionary(x => x.Id);
                foreach (var row in businessRows.Concat(frameRows)) if (row.OperationId is { } id && map.TryGetValue(id, out var op)) row.Operation = op;
            }
            if (follow.IsChecked == true && !historical && CurrentRows.FirstOrDefault() is { } newest && CurrentList.SelectedItem != newest)
            { selecting = true; CurrentList.SelectedItem = newest; selecting = false; }
            selectionVersion = selectionGeneration;
            if (selection?.OperationId is { } selectedId && detailRevision != vm.Snapshot?.Revision) await RefreshOperation(selectedId, selectionVersion, t);
            if (!Current(version) || !Selected(selectionVersion)) return;
            if (selection is { } selected && original is null && (selected.Business?.ObservationId ?? selected.Frame?.ObservationId) is { } observation)
            {
                var frame = await Api.FindObservationFrameAsync(observation, t);
                if (!Current(version) || !Selected(selectionVersion) || frame is null || !selected.Matches(frame)) return;
                if (original is null) await LoadFrame(frame, selectionVersion, t);
                if (!Selected(selectionVersion) || frame.BusinessSequence <= 0) return;
                await LoadInput(frame.BusinessSequence, selected, selectionVersion, t);
                if (Selected(selectionVersion) && selected.OperationId is { } linkedId) await RefreshOperation(linkedId, selectionVersion, t);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!Current(version) || !Selected(selectionVersion)) return;
            feedback.Text = UiText.Get("Evidence.ReadError") + error.Message + UiText.Get("Evidence.Retry");
            ClearImage();
        }
        finally { polling = false; if (active) SetButtons(); }
    }
    void Coverage(long count, bool more)
    {
        coverage.Text = UiText.Format(tabs.SelectedIndex == 0 ? "Evidence.InputCount" : "Evidence.FrameCount",
            CurrentRows.Count, count, UiText.Get(more ? "Evidence.More" : "Evidence.End"));
    }

    internal static Row[] Merge(Row[] current, IEnumerable<Row> incoming, Row? selected)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var merged = current.Concat(incoming).Where(row => keys.Add(row.Key)).OrderByDescending(row => row.Sequence).Take(500).ToArray();
        // A manual selection must survive a reset even when a burst would
        // otherwise evict it from the 500-row display window.
        if (selected is not null && merged.Length == 500 && !merged.Contains(selected))
            merged[^1] = selected;
        return merged;
    }

    static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer scroll) return scroll;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(root, i)) is { } child) return child;
        return null;
    }

    async Task<bool> MergeAsync(IEnumerable<Row> incoming, bool reset, long version, CancellationToken token)
    {
        var list = CurrentList;
        var rows = CurrentRows;
        var batch = incoming.ToArray();
        if (batch.Length == 0 && !reset) return true;
        var previous = reset ? [] : rows.ToArray();
        var selected = reset ? null : list.SelectedItem as Row;
        var selectionVersion = selectionGeneration;
        var pin = follow.IsChecked == true ? null : selected;
        var next = await Task.Run(() => Merge(previous, batch, pin), token);
        if (!Current(version) || selectionVersion != selectionGeneration) return false;
        if (!reset && previous.SequenceEqual(next)) return true;
        if (reset && selection is not null) ClearSelection();
        var scroll = FindScrollViewer(list);
        var offset = scroll?.VerticalOffset ?? 0;
        var anchor = (int)offset;
        var index = anchor >= 0 && anchor < previous.Length ? Array.IndexOf(next, previous[anchor]) : -1;
        replacing = true;
        try
        {
            rows.Replace(next);
            if (selected is not null && next.Contains(selected)) list.SelectedItem = selected;
            if (!reset && follow.IsChecked != true && index >= 0) scroll?.ScrollToVerticalOffset(offset + index - anchor);
        }
        finally { replacing = false; }
        return true;
    }

    async Task Page(bool backwards)
    {
        if (!active || busy || polling || CurrentRows.Count == 0) return;
        polling = true;
        var version = generation;
        var t = lifetime!.Token;
        try
        {
            var boundary = backwards ? CurrentRows[^1].Sequence : CurrentRows[0].Sequence;
            var after = backwards ? 0 : boundary;
            long? before = backwards ? boundary : null;
            if (tabs.SelectedIndex == 0)
            {
                var page = await Api.ReadCameraBusinessAsync(Position.ReaderId, after, before, 200, t);
                if (!Current(version)) return;
                if (page.Rows.Length == 0) { Coverage(page.MatchingCount, false); return; }
                if (!await MergeAsync(page.Rows.Select(x => new Row { Business = x }), true, version, t)) return;
                Coverage(page.MatchingCount, page.HasMore);
            }
            else
            {
                var page = await Api.ReadCameraFramesAsync(viewedSession, Position.ReaderId, after, before, 200, t);
                if (!Current(version)) return;
                if (page.Rows.Length == 0) { Coverage(page.MatchingCount, false); return; }
                if (!await MergeAsync(page.Rows.Select(x => new Row { Frame = x }), true, version, t)) return;
                frameHighWater = page.HighWater;
                Coverage(page.MatchingCount, page.HasMore);
            }
            historical = true;
            // A historical page is not a contiguous prefix of the live feed.
            if (tabs.SelectedIndex == 0) businessInitialized = false;
            else framesInitialized = false;
            follow.IsChecked = false;
            CurrentList.SelectedIndex = 0;
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (Current(version)) feedback.Text = UiText.Format("Evidence.PageFailed", error.Message); }
        finally { polling = false; }
    }
    async Task SelectRow(Row? row)
    {
        if (replacing || !active || row is null || !ReferenceEquals(CurrentList.SelectedItem, row)) return; if (!selecting) follow.IsChecked = false;
        selection = row; var version = previewSelection.Change(); detailRevision = -1; ClearImage(); inputEvidence.Clear(); requestEvidence.Clear(); result.Text = "";
        selectionCancellation?.Cancel(); selectionCancellation?.Dispose(); selectionCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime!.Token); var t = selectionCancellation.Token;
        try
        {
            if (row.Business is { } input)
            {
                await LoadInput(input.Sequence, row, version, t);
                if (!Selected(version)) return;
                var frame = await Api.FindObservationFrameAsync(input.ObservationId, t);
                if (!Selected(version)) return;
                if (frame is not null) await LoadFrame(frame, version, t);
                else caption.Text = UiText.Get("Evidence.NoFrame");
            }
            else if (row.Frame is { } frame)
            {
                await LoadFrame(frame, version, t);
                if (!Selected(version)) return;
                if (frame.BusinessSequence > 0) await LoadInput(frame.BusinessSequence, row, version, t);
                else inputEvidence.Text = frame.Symbols.Length == 0 ? UiText.Get("Evidence.Blank") : UiText.Get("Evidence.Saving");
            }
            if (Selected(version) && row.OperationId is { } id) await RefreshOperation(id, version, t);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (Selected(version)) { ClearImage(); caption.Text = UiText.Get("Evidence.Unreadable") + error.Message; } }
        finally { if (active) SetButtons(); }
    }
    async Task LoadInput(long sequence, Row row, long version, CancellationToken t)
    { var input = await Api.ReadCameraBusinessDetailAsync(sequence, t); if (!Selected(version)) return; inputEvidence.Text = input is null ? UiText.Get("Evidence.Outside") : Protect(Wire.Encode(input), 32768); row.LinkedOperation = input?.OperationId; }
    async Task LoadFrame(CameraFrameMetadata frame, long version, CancellationToken t)
    {
        if (!Selected(version)) return;
        if (selection?.Matches(frame) != true)
            throw new InvalidDataException(UiText.Get("Evidence.Mismatch"));
        var raw = await Api.ReadCameraOriginalAsync(frame.Id, t);
        if (!Selected(version) || frame.DeviceId != Position.ReaderId) return;
        if (raw is null)
        {
            caption.Text = UiText.Format("Evidence.NoImage", frame.FrameNumber, frame.CapturedAt.ToLocalTime());
            selectedFrame = frame with { ImageAvailable = false };
            return;
        }
        var dpi = VisualTreeHelper.GetDpi(viewport);
        var width = Math.Max(1, viewport.ActualWidth * dpi.DpiScaleX);
        var height = Math.Max(1, viewport.ActualHeight * dpi.DpiScaleY);
        var prepared = await Task.Run(() =>
        {
            var bitmap = PrepareBitmap(raw, frame);
            var ratio = Math.Min(width / frame.Width, height / frame.Height);
            if (ratio >= 1) return (Full: bitmap, Fit: bitmap);
            var scaled = new TransformedBitmap(bitmap, new ScaleTransform(ratio, ratio));
            scaled.Freeze();
            return (Full: bitmap, Fit: (BitmapSource)scaled);
        }, t);
        if (!Selected(version) || t.IsCancellationRequested || frame.DeviceId != Position.ReaderId) return;
        original = raw;
        selectedFrame = frame;
        fullSize = prepared.Full;
        preview = prepared.Fit;
        imageLayer.Width = image.Width = marks.Width = frame.Width; imageLayer.Height = image.Height = marks.Height = frame.Height; symbols.ItemsSource = frame.Symbols; symbols.SelectedIndex = frame.Symbols.Length > 0 ? 0 : -1;
        caption.Text = UiText.Format("Evidence.Caption", frame.FrameNumber, frame.CapturedAt.ToLocalTime(), frame.Width, frame.Height, frame.Symbols.Length, frame.DecodeMilliseconds);
        caption.ToolTip = UiText.Format("Evidence.Hash", frame.OriginalSha256, frame.VideoFramesSkippedBefore); ApplyZoom();
    }
    internal static BitmapSource PrepareBitmap(CameraOriginalImage raw, CameraFrameMetadata frame)
    {
        var metadata = raw.Metadata;
        if (metadata.Id != frame.Id || metadata.DeviceId != frame.DeviceId || metadata.SessionId != frame.SessionId ||
            metadata.Width != frame.Width || metadata.Height != frame.Height || metadata.Epoch != frame.Epoch ||
            metadata.FrameNumber != frame.FrameNumber || raw.Gray8.LongLength != (long)frame.Width * frame.Height ||
            metadata.OriginalSha256 != frame.OriginalSha256 || Convert.ToHexString(SHA256.HashData(raw.Gray8)) != frame.OriginalSha256)
            throw new InvalidDataException(UiText.Get("Evidence.ImageMismatch"));
        var bitmap = BitmapSource.Create(frame.Width, frame.Height, 96, 96, PixelFormats.Gray8, null, raw.Gray8, frame.Width);
        bitmap.Freeze();
        return bitmap;
    }

    async Task RefreshOperation(string id, long version, CancellationToken t)
    {
        var value = await Api.ReadCameraOperationDetailAsync(id, t); if (!Selected(version)) return;
        if (value is null) { result.Text = UiText.Get("Evidence.UnknownJob"); return; }
        detailRevision = value.Status.Revision;
        result.Text = ResultText(value.Status) + UiText.Get("Evidence.Request") + (value.Status.RequestId ?? UiText.Get("Evidence.NotCreated")) + UiText.Get("Evidence.Attempts") + value.Status.Attempts;
        var text = UiText.Get("Evidence.JobId") + value.Original.Id; if (value.Original.Wcs?.Request.IntegrationRequest is { } request) text += UiText.Get("Evidence.Body") + Protect(request.Body, 8192);
        if (value.Original.Wcs?.Replies.LastOrDefault()?.HttpResponse is { } response)
        { var length = Math.Min(response.BodyBase64.Length, 10920); length -= length % 4; try { text += UiText.Format("Evidence.Http", response.StatusCode, response.Complete) + Encoding.UTF8.GetString(Convert.FromBase64String(response.BodyBase64[..length])); } catch (FormatException) { text += UiText.Get("Evidence.BadResponse"); } }
        requestEvidence.Text = Protect(text, 32768);
    }
    void ClearImage() { image.Source = null; fullSize = preview = null; marks.Children.Clear(); original = null; selectedFrame = null; symbols.ItemsSource = null; imageLayer.Width = imageLayer.Height = 0; caption.ToolTip = null; caption.Text = UiText.Get("Evidence.SelectImage"); }
    void Zoom(double factor) { fit = false; scale = Math.Clamp(scale * factor, .02, 16); ApplyZoom(); }
    void ApplyZoom()
    { if (original is null) return; image.Source = fit ? preview : fullSize; if (fit) scale = Math.Clamp(Math.Min(Math.Max(1, viewport.ViewportWidth - 8) / original.Metadata.Width, Math.Max(1, viewport.ViewportHeight - 8) / original.Metadata.Height), .02, 16); imageLayer.LayoutTransform = new ScaleTransform(scale, scale); var physicalScale = scale * VisualTreeHelper.GetDpi(viewport).DpiScaleX; zoomText.Text = (physicalScale * 100).ToString("N0") + "%"; RenderOptions.SetBitmapScalingMode(image, physicalScale >= 1 ? BitmapScalingMode.NearestNeighbor : BitmapScalingMode.HighQuality); RenderMarks(); }
    void RenderMarks()
    {
        marks.Children.Clear(); if (original is null || overlay.IsChecked != true) return;
        for (var i = 0; i < original.Metadata.Symbols.Length; i++)
        { var symbol = original.Metadata.Symbols[i]; if (symbol.Corners.Length != 4) continue; var color = symbols.SelectedIndex == i ? "EvidenceSelected" : "EvidenceMarker"; var mark = new Polygon { Points = new PointCollection(symbol.Corners.Select(p => new Point(p.X, p.Y))), StrokeThickness = 2 / scale, Fill = Brushes.Transparent }; mark.SetResourceReference(Shape.StrokeProperty, color); marks.Children.Add(mark); var label = new TextBlock { Text = (i + 1) + " " + symbol.Format + " · " + Short(symbol.Text, 32), FontSize = 14 / scale }; label.SetResourceReference(TextBlock.ForegroundProperty, "EvidenceInk"); label.SetResourceReference(TextBlock.BackgroundProperty, color); Canvas.SetLeft(label, Math.Clamp(symbol.Corners.Min(p => p.X), 0, Math.Max(0, original.Metadata.Width - 1))); Canvas.SetTop(label, Math.Clamp(symbol.Corners.Min(p => p.Y) - 20 / scale, 0, Math.Max(0, original.Metadata.Height - 1))); marks.Children.Add(label); }
    }
    static string InputText(string value) => value switch { "Admitted" => UiText.Get("Evidence.Admitted"), "Rejected" => UiText.Get("Evidence.Rejected"), "Blocked" => UiText.Get("Evidence.Blocked"), "Duplicate" => UiText.Get("Evidence.Duplicate"), _ => value };
    static string ResultText(CameraOperationStatus value) => value.BusinessAccepted ? UiText.Get("Evidence.Accepted") + StateText(value.State) : value.StageState switch { "Unknown" => UiText.Get("Evidence.Unknown"), "Rejected" => UiText.Get("Evidence.Denied"), "Prepared" => UiText.Get("Evidence.Prepared"), _ => UiText.Get("Evidence.State") + StateText(value.State) };
    static string StateText(string value) => value switch { "SlotResolved" => UiText.Get("Evidence.Assigned"), "WcsUnknown" => UiText.Get("Evidence.Unknown"), "PhysicalCompleted" => UiText.Get("Evidence.Completed"), "Prepared" => UiText.Get("Evidence.Ready"), "Abandoned" => UiText.Get("Evidence.Abandoned"), "WcsRejected" => UiText.Get("Evidence.Refused"), _ => value };
    static string SessionText(string value) => value switch { "Idle" => UiText.Get("Evidence.Idle"), "Preparing" => UiText.Get("Evidence.Preparing"), "Transitioning" => UiText.Get("Evidence.Switching"), "Active" => UiText.Get("Evidence.Recording"), "Closed" => UiText.Get("Evidence.Closed"), "Expired" => UiText.Get("Evidence.Expired"), "Faulted" => UiText.Get("Evidence.Fault"), "Suspended" => UiText.Get("Evidence.Stopped"), "RecoveryFenced" => UiText.Get("Evidence.Legacy"), "Unavailable" => UiText.Get("Evidence.Offline"), "Stopped" => UiText.Get("Evidence.Stopped"), "Interrupted" => UiText.Get("Evidence.Interrupted"), _ => value };
    static string Short(string value, int length) => value.Length > length ? value[..length] + "…" : value;
    static string Protect(string value, int limit) => DiagnosticText.Protect(value[..Math.Min(value.Length, limit)]) + (value.Length > limit ? UiText.Get("Evidence.Truncated") : "");
    static Button Button(string text) => new() { Content = text, MinHeight = 44, Padding = new(12, 6, 12, 6), Margin = new(0, 0, 8, 6) };
    static TextBlock Label(string text) { var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = UiTypography.Label, Margin = new(0, 4, 0, 6) }; label.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); return label; }
    static TextBlock Title(string text) => new() { Text = text, FontSize = UiTypography.Group, FontWeight = UiTypography.Emphasis, Margin = new(0, 8, 0, 8) };
    static TextBox Number(string text) => new() { Text = text, MaxLength = 6, MinWidth = 80, MaxWidth = 120 };
    static TextBox ReadOnly() => new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Height = 190, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    static WrapPanel Wrap(params UIElement[] controls) { var row = new WrapPanel { Margin = new(0, 8, 0, 0) }; foreach (var control in controls) row.Children.Add(control); return row; }
    static FrameworkElement Field(string text, UIElement control) { var field = new StackPanel { Margin = new(0, 0, 16, 0) }; var label = Label(text); AutomationProperties.SetLabeledBy(control, label); AutomationProperties.SetName(control, text); field.Children.Add(label); field.Children.Add(control); return field; }
    static ListBox List()
    {
        var list = new ListBox { Height = 260, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var text = new FrameworkElementFactory(typeof(TextBlock)); text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(Row.Label))); text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap); text.SetValue(MarginProperty, new Thickness(4, 6, 4, 6));
        list.ItemTemplate = new DataTemplate { VisualTree = text }; ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetIsVirtualizing(list, true); VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling); ScrollViewer.SetCanContentScroll(list, true); return list;
    }
}
