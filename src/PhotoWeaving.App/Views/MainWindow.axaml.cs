using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PhotoWeaving.App.CanvasView;
using PhotoWeaving.App.Diagnostics;
using PhotoWeaving.App.Localization;
using PhotoWeaving.App.ViewModels;
using PhotoWeaving.App.Views.Export;
using PhotoWeaving.App.Views.Inspector;
using PhotoWeaving.App.Views.Sets;
using PhotoWeaving.App.Views.Sources;

namespace PhotoWeaving.App.Views;

public partial class MainWindow : Window
{
    /// <summary>Smallest client size in DIP; covers the smallest tested layout (1920×1080 at 150%, maximised).</summary>
    public static readonly Size MinimumClientSize = new(1280, 640);

    /// <summary>From this client width (DIP) panels use the wide sizes (class <c>wide</c>).</summary>
    public const double WidePanelsFromWidth = 1680;

    private bool _leftPanelOpen = true;
    private bool _rightPanelOpen = true;

    public MainWindow()
    {
        InitializeComponent();
        MinWidth = MinimumClientSize.Width;
        MinHeight = MinimumClientSize.Height;
        SyncLanguageChecks();
        SyncPanels();
        Localizer.Instance.CultureChanged += OnCultureChanged;
        Closed += (_, _) => Localizer.Instance.CultureChanged -= OnCultureChanged;
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnToolKeyDown, RoutingStrategies.Bubble);
        UpdatePanelWidthClass(ClientSize.Width);
        AddViewShortcuts();
        UpdateZoomName();
        PreviewCanvas.ViewModel.PropertyChanged += (_, _) => UpdatePendingStatus();
    }

    /// <summary>View → Fit view (Ctrl+0, also on the numeric keypad).</summary>
    public static readonly KeyGesture FitViewGesture = new(Key.D0, KeyModifiers.Control);

    /// <summary>View → 100 % (Ctrl+1, also on the numeric keypad).</summary>
    public static readonly KeyGesture ActualSizeGesture = new(Key.D1, KeyModifiers.Control);

    private void AddViewShortcuts()
    {
        var fit = new RelayCommand(() => PreviewCanvas.FitView());
        var actual = new RelayCommand(() => PreviewCanvas.ActualSize());
        ViewFitItem.InputGesture = FitViewGesture;
        ViewActualSizeItem.InputGesture = ActualSizeGesture;
        AddShortcut(FitViewGesture.Key, FitViewGesture.KeyModifiers, fit);
        AddShortcut(Key.NumPad0, KeyModifiers.Control, fit);
        AddShortcut(ActualSizeGesture.Key, ActualSizeGesture.KeyModifiers, actual);
        AddShortcut(Key.NumPad1, KeyModifiers.Control, actual);
        var zoomIn = new RelayCommand(() => ZoomStep(+1));
        var zoomOut = new RelayCommand(() => ZoomStep(-1));
        AddShortcut(ZoomInGesture.Key, ZoomInGesture.KeyModifiers, zoomIn);
        AddShortcut(Key.Add, KeyModifiers.Control, zoomIn);
        AddShortcut(ZoomOutGesture.Key, ZoomOutGesture.KeyModifiers, zoomOut);
        AddShortcut(Key.Subtract, KeyModifiers.Control, zoomOut);
        AttachZoomMenu();
    }

    /// <summary>Ctrl++ (also on the numeric keypad): the next zoom step of the zoom menu above the current zoom.</summary>
    public static readonly KeyGesture ZoomInGesture = new(Key.OemPlus, KeyModifiers.Control);

    /// <summary>Ctrl+- (also on the numeric keypad): the next zoom step of the zoom menu below the current zoom.</summary>
    public static readonly KeyGesture ZoomOutGesture = new(Key.OemMinus, KeyModifiers.Control);

    /// <summary>
    /// The zoom step after <paramref name="zoom"/> in <paramref name="direction"/> (positive: larger), or null when
    /// <paramref name="zoom"/> is already at or past the last step that way.
    /// </summary>
    internal static double? NextZoomStep(double zoom, int direction)
    {
        const double tolerance = 1e-6;
        return direction > 0
            ? ZoomMenuSteps.Where(s => s > zoom * (1 + tolerance)).Cast<double?>().FirstOrDefault()
            : ZoomMenuSteps.Where(s => s < zoom * (1 - tolerance)).Cast<double?>().LastOrDefault();
    }

    private void ZoomStep(int direction)
    {
        var canvas = PreviewCanvas.ViewModel;
        if (canvas.CanvasWidthPx <= 0) return;
        if (NextZoomStep(canvas.Zoom, direction) is double step) PreviewCanvas.ZoomTo(step);
    }

    /// <summary>Zoom steps of the status bar menu after Fit view; 1 = 100 %.</summary>
    public static IReadOnlyList<double> ZoomMenuSteps { get; } = [0.5, 1, 2];

    /// <summary>Menu of the zoom value in the status bar, opened by a click, Enter or Space while a canvas is shown.</summary>
    internal MenuFlyout ZoomMenu { get; } = new() { Placement = PlacementMode.TopEdgeAlignedLeft };

    private void AttachZoomMenu()
    {
        CreateZoomMenuItems();
        ZoomMenu.Opening += (_, _) => FillZoomMenu();
        ZoomButton.Click += (_, _) => OpenZoomMenu();
    }

    /// <summary>Opens the zoom menu above the zoom value; nothing happens without a canvas.</summary>
    internal void OpenZoomMenu()
    {
        if (PreviewCanvas.ViewModel.CanvasWidthPx <= 0) return;
        ZoomMenu.ShowAt(ZoomButton);
    }

    /// <summary>
    /// Items are created once, before the first opening: the open menu does not pick up items added while it opens.
    /// Headers are set on every opening, so they follow the current language.
    /// </summary>
    private void CreateZoomMenuItems()
    {
        var fit = new MenuItem { Name = "ZoomFitItem", InputGesture = FitViewGesture };
        fit.Click += (_, _) => PreviewCanvas.FitView();
        ZoomMenu.Items.Add(fit);
        foreach (double step in ZoomMenuSteps)
        {
            var item = new MenuItem
            {
                Name = FormattableString.Invariant($"Zoom{step * 100:0}Item"),
                InputGesture = step == 1 ? ActualSizeGesture : null,
            };
            item.Click += (_, _) => PreviewCanvas.ZoomTo(step);
            ZoomMenu.Items.Add(item);
        }
    }

    private void FillZoomMenu()
    {
        var items = ZoomMenu.Items.OfType<MenuItem>().ToList();
        items[0].Header = Localizer.Instance["Canvas_FitView"];
        for (int i = 0; i < ZoomMenuSteps.Count; i++)
            items[i + 1].Header = string.Format(CultureInfo.CurrentCulture, Localizer.Instance["Canvas_ZoomFormat"], ZoomMenuSteps[i] * 100);
    }

    private void OnFitViewClick(object? sender, RoutedEventArgs e) => PreviewCanvas.FitView();

    private void OnActualSizeClick(object? sender, RoutedEventArgs e) => PreviewCanvas.ActualSize();

    /// <summary>Zoom and canvas size come from the canvas once a project feeds it; without one they stay "—".</summary>
    private void UpdateCanvasStatus()
    {
        var canvas = PreviewCanvas.ViewModel;
        bool hasCanvas = canvas.CanvasWidthPx > 0;
        ZoomValue.Text = hasCanvas ? canvas.ZoomText : Localizer.Instance["Status_NoValue"];
        ZoomButton.IsEnabled = hasCanvas;
        UpdateZoomName();
        CanvasSizeValue.Text = hasCanvas ? canvas.CanvasSizeText : Localizer.Instance["Status_NoValue"];
    }

    private void UpdatePendingStatus()
    {
        var canvas = PreviewCanvas.ViewModel;
        PendingValue.Text = canvas.PendingText;
        PendingValue.IsVisible = canvas.IsComputing;
        PendingSeparator.IsVisible = canvas.IsComputing;
    }

    /// <summary>Preview problems shown in the status bar; null without a project.</summary>
    public PreviewStatusViewModel? PreviewStatus { get; private set; }

    private void UpdatePreviewStatus()
    {
        var text = PreviewStatus?.Text ?? "";
        PreviewErrorText.Text = text;
        ToolTip.SetTip(PreviewErrorText, text.Length > 0 ? text : null);
        PreviewErrorText.IsVisible = text.Length > 0;
        PreviewErrorSeparator.IsVisible = text.Length > 0;
        UpdateToolHintVisibility();
    }

    /// <summary>A preview problem takes the free part of the status bar: the tool hint is hidden while one is shown.</summary>
    private void UpdateToolHintVisibility() =>
        ToolHintText.IsVisible = Tools is not null && string.IsNullOrEmpty(PreviewErrorText.Text);

    public bool LeftPanelOpen
    {
        get => _leftPanelOpen;
        set { _leftPanelOpen = value; SyncPanels(); }
    }

    public bool RightPanelOpen
    {
        get => _rightPanelOpen;
        set { _rightPanelOpen = value; SyncPanels(); }
    }

    /// <summary>Tab: hides both panels when any is open, otherwise shows both.</summary>
    public void TogglePanels()
    {
        bool show = !_leftPanelOpen && !_rightPanelOpen;
        _leftPanelOpen = show;
        _rightPanelOpen = show;
        SyncPanels();
    }

    private void SyncPanels()
    {
        LeftPanelArea.IsVisible = _leftPanelOpen;
        RightPanelArea.IsVisible = _rightPanelOpen;
        LeftPanelToggle.IsChecked = _leftPanelOpen;
        RightPanelToggle.IsChecked = _rightPanelOpen;
        ViewLeftPanelItem.IsChecked = _leftPanelOpen;
        ViewRightPanelItem.IsChecked = _rightPanelOpen;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ClientSizeProperty) UpdatePanelWidthClass(ClientSize.Width);
    }

    private void UpdatePanelWidthClass(double clientWidth)
    {
        if (LeftPanelArea is null) return; // ClientSize is first set by the base constructor
        bool wide = clientWidth >= WidePanelsFromWidth;
        LeftPanelArea.Classes.Set("wide", wide);
        RightPanelArea.Classes.Set("wide", wide);
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Tab || e.KeyModifiers != KeyModifiers.None) return;
        // Inside text input (also the text box of a NumericUpDown) Tab keeps moving the focus.
        if (FocusManager?.GetFocusedElement() is TextBox) return;
        TogglePanels();
        e.Handled = true;
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        SyncLanguageChecks();
        UpdateZoomName();
    }

    /// <summary>UI Automation name of the zoom button carries the current zoom, as the text next to it shows it.</summary>
    private void UpdateZoomName()
    {
        var canvas = PreviewCanvas.ViewModel;
        string label = Localizer.Instance["Status_Zoom"];
        AutomationProperties.SetName(ZoomButton, canvas.CanvasWidthPx > 0 ? $"{label} {canvas.ZoomText}" : label);
    }

    private void SyncLanguageChecks()
    {
        var culture = Localizer.Instance.Culture;
        LanguageEnglishItem.IsChecked = Equals(culture, Localizer.English);
        LanguagePolishItem.IsChecked = Equals(culture, Localizer.Polish);
    }

    private void OnEnglishClick(object? sender, RoutedEventArgs e) => ChangeLanguage(Localizer.English);

    private void OnPolishClick(object? sender, RoutedEventArgs e) => ChangeLanguage(Localizer.Polish);

    private void ChangeLanguage(System.Globalization.CultureInfo culture)
    {
        if (Project is { } project) project.SetLanguage(culture);
        else Localizer.Instance.SetCulture(culture);
    }

    private void OnExitClick(object? sender, RoutedEventArgs e) => Close();

    /// <summary>Select tool shortcut.</summary>
    public const Key SelectToolKey = Key.V;

    /// <summary>Curve tool shortcut.</summary>
    public const Key CurveToolKey = Key.P;

    /// <summary>Brush tool shortcut.</summary>
    public const Key BrushToolKey = Key.B;

    /// <summary>Swaps the brush mode „góra”/„dół” while the Brush tool is active.</summary>
    public const Key BrushModeKey = Key.X;

    /// <summary>Canvas tool choice of the attached project; null without a project (Select only).</summary>
    public CanvasToolsViewModel? Tools { get; private set; }

    /// <summary>Curve tool of the attached project; null without a project.</summary>
    public CurveTool? CurveTool { get; private set; }

    /// <summary>Brush tool of the attached project; null without a project.</summary>
    public BrushTool? BrushTool { get; private set; }

    private SourceTransformTool? _selectTool;

    private void OnSelectToolClick(object? sender, RoutedEventArgs e)
    {
        if (Tools is not null) Tools.Active = CanvasToolKind.Select;
        SyncTools();
    }

    private void OnCurveToolClick(object? sender, RoutedEventArgs e)
    {
        if (Tools is not null) Tools.Active = CanvasToolKind.Curve;
        SyncTools();
    }

    private void OnBrushToolClick(object? sender, RoutedEventArgs e)
    {
        if (Tools is not null) Tools.Active = CanvasToolKind.Brush;
        SyncTools();
    }

    /// <summary>Tool buttons and the active canvas tool follow <see cref="Tools"/>.</summary>
    private void SyncTools()
    {
        var active = Tools?.Active ?? CanvasToolKind.Select;
        SelectToolButton.IsChecked = active == CanvasToolKind.Select;
        CurveToolButton.IsChecked = active == CanvasToolKind.Curve;
        BrushToolButton.IsChecked = active == CanvasToolKind.Brush;
        ApplyEditMode(Tools?.Mode ?? EditMode.None);
        if (Tools is null) return;
        CurveToolButton.IsEnabled = Tools.CanUseCurve;
        BrushToolButton.IsEnabled = Tools.CanUseBrush;
        if (active != CanvasToolKind.Curve && CurveTool is { IsDrawing: true }) CurveTool.Cancel();
        PreviewCanvas.Tool = active switch
        {
            CanvasToolKind.Curve => CurveTool,
            CanvasToolKind.Brush => BrushTool,
            _ => _selectTool,
        };
    }

    /// <summary>Edit mode shown now; the window carries class <c>editPhoto</c> or <c>editStrips</c> for the mode styles.</summary>
    public EditMode EditMode { get; private set; }

    private void ApplyEditMode(EditMode mode)
    {
        EditMode = mode;
        Classes.Set("editPhoto", mode == EditMode.Photo);
        Classes.Set("editStrips", mode == EditMode.Strips);
        ModeIndicator.IsVisible = mode != EditMode.None;
        ModePhotoText.IsVisible = mode == EditMode.Photo;
        ModeStripsText.IsVisible = mode == EditMode.Strips;
    }

    /// <summary>V, P and B switch the canvas tool, X swaps the brush mode; not while typing in a text field.</summary>
    private void OnToolKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || Tools is null || Panels is null || e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key is not (SelectToolKey or CurveToolKey or BrushToolKey or BrushModeKey)) return;
        if (FocusManager?.GetFocusedElement() is TextBox) return;
        if (e.Key == BrushModeKey)
        {
            if (!Tools.IsBrushActive) return;
            Panels.Overrides.ToggleMode();
        }
        else
        {
            Tools.Active = e.Key switch
            {
                CurveToolKey => CanvasToolKind.Curve,
                BrushToolKey => CanvasToolKind.Brush,
                _ => CanvasToolKind.Select,
            };
            SyncTools();
        }
        e.Handled = true;
    }

    private void OnLeftPanelToggleClick(object? sender, RoutedEventArgs e) => LeftPanelOpen = LeftPanelToggle.IsChecked == true;

    private void OnRightPanelToggleClick(object? sender, RoutedEventArgs e) => RightPanelOpen = RightPanelToggle.IsChecked == true;

    private void OnLeftPanelMenuClick(object? sender, RoutedEventArgs e) => LeftPanelOpen = !_leftPanelOpen;

    private void OnRightPanelMenuClick(object? sender, RoutedEventArgs e) => RightPanelOpen = !_rightPanelOpen;

    private void OnTogglePanelsClick(object? sender, RoutedEventArgs e) => TogglePanels();

    private void OnLeftPanelCollapseClick(object? sender, RoutedEventArgs e) => LeftPanelOpen = false;

    private void OnRightPanelCollapseClick(object? sender, RoutedEventArgs e) => RightPanelOpen = false;

    // ---- project view model ----

    private bool _closeConfirmed;

    /// <summary>The open document; null for a window shown without a project (layout tests).</summary>
    public ProjectViewModel? Project { get; private set; }

    /// <summary>Set list and selection panel of the attached project; null without a project.</summary>
    public PanelsViewModel? Panels { get; private set; }

    /// <summary>Scene of the canvas built from the attached project and its proxies; null without a project.</summary>
    public ProjectCanvasScene? CanvasScene { get; private set; }

    /// <summary>
    /// Connects the document: window title, the canvas scene and its Select tool, zoom and canvas size in the status bar, sources and sets in the left panel slot, the selection panel in the right one, cache usage and preview errors in the status bar, File/Edit menu commands, shortcuts
    /// (Ctrl+N/O/S, Ctrl+Shift+S, Ctrl+Z, Ctrl+Y, Ctrl+Shift+Z) and the question about unsaved changes on close.
    /// Preview errors are written to <paramref name="errorLog"/> when given.
    /// </summary>
    public void AttachProject(ProjectViewModel project, ErrorLog? errorLog = null)
    {
        Project = project;
        DataContext = project;
        Bind(TitleProperty, project.ObserveProperty(nameof(ProjectViewModel.Title), () => project.Title));
        Panels = new PanelsViewModel(project);
        LeftPanelSlot.Content = new LeftPanelView(
            new SourcesView { DataContext = project.Sources },
            new StripSetsView { DataContext = Panels.Sets });
        RightPanelSlot.Content = new InspectorView { DataContext = Panels };
        Closed += (_, _) => Panels?.Dispose();
        CanvasScene = new ProjectCanvasScene(project);
        PreviewCanvas.Scene = CanvasScene;
        _selectTool = new SourceTransformTool(project, Panels, PreviewCanvas);
        CurveTool = new CurveTool(project, Panels, PreviewCanvas, new SelectionCurveTargets(project, Panels));
        BrushTool = new BrushTool(project, Panels, PreviewCanvas, CanvasScene);
        Tools = new CanvasToolsViewModel(project, Panels);
        Tools.PropertyChanged += (_, _) => SyncTools();
        CurveToolButton.ClearValue(ToolTip.TipProperty); // drop the "not available" resource binding, the tools follow the selection
        CurveToolButton.Bind(ToolTip.TipProperty, Tools.ObserveProperty(nameof(CanvasToolsViewModel.CurveTip), () => Tools.CurveTip));
        BrushToolButton.ClearValue(ToolTip.TipProperty);
        BrushToolButton.Bind(ToolTip.TipProperty, Tools.ObserveProperty(nameof(CanvasToolsViewModel.BrushTip), () => Tools.BrushTip));
        var hint = Tools.ObserveProperty(nameof(CanvasToolsViewModel.ActiveHint), () => Tools.ActiveHint);
        ToolHintText.Bind(TextBlock.TextProperty, hint);
        ToolHintText.Bind(ToolTip.TipProperty, hint);
        UpdateToolHintVisibility();
        SyncTools();
        Closed += (_, _) =>
        {
            PreviewCanvas.Tool = null;
            _selectTool?.Dispose();
            CurveTool?.Dispose();
            BrushTool?.Dispose();
            Tools?.Dispose();
        };
        ZoomValue.ClearValue(TextBlock.TextProperty); // drop the "—" resource binding, the canvas sets the text now
        CanvasSizeValue.ClearValue(TextBlock.TextProperty);
        PreviewCanvas.ViewModel.PropertyChanged += (_, _) => UpdateCanvasStatus();
        UpdateCanvasStatus();
        PreviewStatus = new PreviewStatusViewModel(PreviewCanvas.ViewModel, CanvasScene, project, errorLog);
        PreviewStatus.PropertyChanged += (_, _) => UpdatePreviewStatus();
        UpdatePreviewStatus();
        Closed += (_, _) => PreviewStatus?.Dispose();
        Closed += (_, _) => CanvasScene?.Dispose();
        CacheValue.Bind(TextBlock.TextProperty,
            project.Sources.ObserveProperty(nameof(SourcesViewModel.CacheUsageText), () => project.Sources.CacheUsageText));
        var newCommand = new EntryCommittingCommand(this, project.NewCommand);
        var open = new EntryCommittingCommand(this, project.OpenCommand);
        var save = new EntryCommittingCommand(this, project.SaveCommand);
        var saveAs = new EntryCommittingCommand(this, project.SaveAsCommand);
        var undo = new EntryCommittingCommand(this, project.UndoCommand);
        var redo = new EntryCommittingCommand(this, project.RedoCommand);
        FileNewItem.Command = newCommand;
        FileOpenItem.Command = open;
        FileSaveItem.Command = save;
        FileSaveAsItem.Command = saveAs;
        EditUndoItem.Command = undo;
        EditRedoItem.Command = redo;
        AddMenuShortcut(FileNewItem, NewGesture, newCommand);
        AddMenuShortcut(FileOpenItem, OpenGesture, open);
        AddMenuShortcut(FileSaveItem, SaveGesture, save);
        AddMenuShortcut(FileSaveAsItem, SaveAsGesture, saveAs);
        AddMenuShortcut(EditUndoItem, UndoGesture, undo);
        AddMenuShortcut(EditRedoItem, RedoGesture, redo);
        AddShortcut(Key.Z, KeyModifiers.Control | KeyModifiers.Shift, redo);
        Panels.SelectionChanging += (_, _) => EntryCommit.CommitFocused(this);
        Closing += OnClosingProject;
        AttachExport(project);
        AttachStartGuide(project, open);
    }

    /// <summary>Start card, second photo hint and dropped files.</summary>
    public StartGuideViewModel? StartGuide { get; private set; }

    private void AttachStartGuide(ProjectViewModel project, System.Windows.Input.ICommand open)
    {
        var guide = StartGuide = new StartGuideViewModel(project, Panels?.Canvas, Tools);
        Closed += (_, _) => guide.Dispose();
        StartCard.DataContext = guide;
        StartCard.Bind(IsVisibleProperty, guide.ObserveProperty(nameof(StartGuideViewModel.ShowsStartCard), () => guide.ShowsStartCard));
        SecondPhotoHint.Bind(IsVisibleProperty,
            guide.ObserveProperty(nameof(StartGuideViewModel.ShowsSecondPhotoHint), () => guide.ShowsSecondPhotoHint));
        StartAddPhotosButton.Command = project.Sources.ImportCommand;
        StartOpenProjectButton.Command = open;
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private static void OnDragOver(object? sender, DragEventArgs e) =>
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (StartGuide is not { } guide) return;
        var paths = DroppedPaths(e.DataTransfer);
        if (paths.Count == 0) return;
        e.Handled = true;
        EntryCommit.CommitFocused(this);
        await guide.DropAsync(paths);
    }

    /// <summary>Local paths of the files in a drop; items without one (virtual files) are left out.</summary>
    internal static IReadOnlyList<string> DroppedPaths(IDataTransfer data) =>
        data.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];

    /// <summary>Export window while it is open.</summary>
    internal ExportWindow? ExportDialog { get; private set; }

    /// <summary>Cache settings window while it is open.</summary>
    internal CacheSettingsWindow? CacheSettingsDialog { get; private set; }

    /// <summary>
    /// Export button and File → Export, enabled while the project has sources, open the export window; File → Cache settings
    /// and the cache value in the status bar open the cache settings.
    /// </summary>
    private void AttachExport(ProjectViewModel project)
    {
        var export = new RelayCommand(() => _ = ShowExportAsync(), () => project.Sources.Items.Count > 0);
        var cache = new RelayCommand(() => _ = ShowCacheSettingsAsync());
        ExportButton.ClearValue(IsEnabledProperty);
        FileExportItem.ClearValue(IsEnabledProperty);
        FileCacheSettingsItem.ClearValue(IsEnabledProperty);
        ExportButton.Command = export;
        FileExportItem.Command = export;
        AddMenuShortcut(FileExportItem, ExportGesture, new EntryCommittingCommand(this, export));
        FileCacheSettingsItem.Command = cache;
        ExportButton.ClearValue(ToolTip.TipProperty);
        FileExportItem.ClearValue(ToolTip.TipProperty);
        var tip = project.Sources.ObserveProperty(nameof(SourcesViewModel.Count),
            () => Localizer.Instance[project.Sources.Items.Count > 0 ? "Export_Tip" : "Export_NoSources"]);
        ExportButton.Bind(ToolTip.TipProperty, tip);
        FileExportItem.Bind(ToolTip.TipProperty, tip);
        project.Sources.Items.CollectionChanged += (_, _) => export.Refresh();

        CacheValue.Background = Avalonia.Media.Brushes.Transparent;
        CacheValue.Cursor = new Cursor(StandardCursorType.Hand);
        CacheValue.Bind(ToolTip.TipProperty, new Avalonia.Data.ReflectionBinding("[Status_Cache_Tip]")
        {
            Source = Localizer.Instance,
            Mode = Avalonia.Data.BindingMode.OneWay,
        });
        CacheValue.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(CacheValue).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            _ = ShowCacheSettingsAsync();
        };
    }

    /// <summary>Opens the export window over this one; while it is open, activates it instead.</summary>
    public async Task ShowExportAsync()
    {
        if (Project is null) return;
        if (ExportDialog is not null)
        {
            ExportDialog.Activate();
            return;
        }
        EntryCommit.CommitFocused(this); // the export uses the project with the typed value
        Project.Export.Refresh();
        var window = new ExportWindow { DataContext = Project.Export };
        ExportDialog = window;
        try
        {
            await window.ShowDialog(this);
        }
        finally
        {
            ExportDialog = null;
        }
    }

    /// <summary>Opens the cache settings over this window; true when they were applied.</summary>
    public async Task<bool> ShowCacheSettingsAsync()
    {
        if (Project is null) return false;
        if (CacheSettingsDialog is not null)
        {
            CacheSettingsDialog.Activate();
            return false;
        }
        var window = new CacheSettingsWindow { DataContext = Project.CreateCacheSettings() };
        CacheSettingsDialog = window;
        try
        {
            await window.ShowDialog(this);
            return window.Applied;
        }
        finally
        {
            CacheSettingsDialog = null;
        }
    }

    /// <summary>
    /// Project command of the File and Edit menus and their shortcuts: commits the entry field with the focus
    /// first, so Save, Save as, New, Open, Undo and Redo act on a document that already holds the typed value. Can run
    /// while an uncommitted entry is shown even when <see cref="Inner"/> cannot (Ctrl+Z after the first typed entry).
    /// </summary>
    internal sealed class EntryCommittingCommand(TopLevel root, System.Windows.Input.ICommand inner) : System.Windows.Input.ICommand
    {
        public System.Windows.Input.ICommand Inner { get; } = inner;

        public event EventHandler? CanExecuteChanged
        {
            add => Inner.CanExecuteChanged += value;
            remove => Inner.CanExecuteChanged -= value;
        }

        public bool CanExecute(object? parameter) => Inner.CanExecute(parameter) || EntryCommit.HasPendingEntry(root);

        public void Execute(object? parameter)
        {
            EntryCommit.CommitFocused(root);
            if (Inner.CanExecute(parameter)) Inner.Execute(parameter);
        }
    }

    private void AddShortcut(Key key, KeyModifiers modifiers, System.Windows.Input.ICommand command) =>
        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(key, modifiers), Command = command });

    /// <summary>A window shortcut shown next to its menu item: the item displays the same gesture the window binds.</summary>
    private void AddMenuShortcut(MenuItem item, KeyGesture gesture, System.Windows.Input.ICommand command)
    {
        item.InputGesture = gesture;
        AddShortcut(gesture.Key, gesture.KeyModifiers, command);
    }

    /// <summary>File and Edit shortcuts, shown in their menus. Redo also answers Ctrl+Shift+Z, which the menu does not show.</summary>
    public static readonly KeyGesture NewGesture = new(Key.N, KeyModifiers.Control);
    public static readonly KeyGesture OpenGesture = new(Key.O, KeyModifiers.Control);
    public static readonly KeyGesture SaveGesture = new(Key.S, KeyModifiers.Control);
    public static readonly KeyGesture SaveAsGesture = new(Key.S, KeyModifiers.Control | KeyModifiers.Shift);
    public static readonly KeyGesture ExportGesture = new(Key.E, KeyModifiers.Control);
    public static readonly KeyGesture UndoGesture = new(Key.Z, KeyModifiers.Control);
    public static readonly KeyGesture RedoGesture = new(Key.Y, KeyModifiers.Control);

    private async void OnClosingProject(object? sender, WindowClosingEventArgs e)
    {
        if (_closeConfirmed || Project is null) return;
        EntryCommit.CommitFocused(this); // a typed entry counts as an unsaved change
        if (Project.TryCloseWithoutQuestion()) return;
        e.Cancel = true;
        if (!await Project.ConfirmCloseAsync()) return;
        _closeConfirmed = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(Close);
    }
}
