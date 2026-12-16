using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using RevitGeoSuite.FloorPlanExport.Core.Standards;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using RevitGeoSuite.SharedUI.Theme;
using WinForms = System.Windows.Forms;

namespace RevitGeoSuite.FloorPlanExport.StarterKit;

/// <summary>
/// Lightweight bilingual EN/JA WPF modal dialog for <see cref="NewKanizuProjectCommand"/>.
/// Collects station metadata, federation mode, level stack, optional worksharing/workset setup,
/// and stale-identity clear confirmation, validating interactively via <see cref="NewKanizuProjectPlanner"/>.
/// </summary>
public sealed class NewKanizuProjectDialog : Window
{
    private readonly NewKanizuProjectLanguage _language;
    private readonly StaleIdentitySnapshot? _activeDocumentStaleSnapshot;
    private readonly bool _hasEditableActiveDocument;
    private readonly string? _defaultStarterKitOutputDirectory;
    private readonly Func<string, StarterKitGenerationResult>? _generateStarterKit;

    private readonly RadioButton _createFromTemplateRadio;
    private readonly RadioButton _initializeOpenDocRadio;
    private readonly TextBox _templatePathBox;
    private readonly Button _browseTemplateButton;
    private readonly Button _generateStarterKitButton;
    private readonly TextBlock _starterKitStatusText;
    private readonly TextBox _stationNameBox;
    private readonly TextBox _stationCodeBox;
    private readonly TextBox _buildingSlugBox;
    private readonly ComboBox _federationModeCombo;
    private readonly TextBox _hubModelIdBox;
    private readonly TextBox _levelsBox;
    private readonly CheckBox _enableWorksharingBox;
    private readonly CheckBox _createExportViewsBox;
    private readonly CheckBox _createWorkingViewsBox;
    private readonly CheckBox _createAreaViewsBox;
    private readonly CheckBox _clearStaleIdentityBox;
    private readonly TextBlock _staleBannerText;
    private readonly ScrollViewer _validationScroll;
    private readonly TextBlock _validationText;
    private readonly Button _cancelButton;
    private readonly Button _okButton;

    private bool _isGenerating;

    public NewKanizuProjectDialog(
        NewKanizuProjectLanguage language,
        StaleIdentitySnapshot? activeDocumentStaleSnapshot,
        bool hasEditableActiveDocument,
        string? defaultTemplatePath = null,
        string? defaultStarterKitOutputDirectory = null,
        Func<string, StarterKitGenerationResult>? generateStarterKit = null)
    {
        _language = language;
        _activeDocumentStaleSnapshot = activeDocumentStaleSnapshot;
        _hasEditableActiveDocument = hasEditableActiveDocument;
        _defaultStarterKitOutputDirectory = string.IsNullOrWhiteSpace(defaultStarterKitOutputDirectory)
            ? null
            : defaultStarterKitOutputDirectory!.Trim();
        _generateStarterKit = generateStarterKit;

        Rect workArea = SystemParameters.WorkArea;
        NewKanizuProjectDialogMetrics metrics = NewKanizuProjectDialogMetrics.ComputeForWorkArea(
            workArea.Width,
            workArea.Height);

        Title = NewKanizuProjectStrings.CommandTitle(language);
        Width = metrics.Width;
        Height = metrics.Height;
        MinWidth = metrics.MinWidth;
        MinHeight = metrics.MinHeight;
        MaxWidth = metrics.MaxWidth;
        MaxHeight = metrics.MaxHeight;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.CanResize;
        Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC));

        SolidColorBrush dividerBrush = new(Color.FromRgb(0xE2, 0xE8, 0xF0));
        SolidColorBrush accentBrush = new(KanizuTokens.Primary);

        // 3-row shell: pinned header (Auto) + scrollable form body (*) + pinned footer (Auto).
        // Keeping the action buttons in an Auto bottom row guarantees they are never clipped off-screen.
        Grid rootGrid = new();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Row 0: Pinned header
        Border headerBorder = new()
        {
            Background = Brushes.White,
            BorderBrush = dividerBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 14, 18, 12),
        };
        StackPanel headerPanel = new() { Orientation = Orientation.Vertical };
        headerPanel.Children.Add(new TextBlock
        {
            Text = NewKanizuProjectStrings.CommandTitle(language),
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = accentBrush,
            Margin = new Thickness(0, 0, 0, 4),
        });
        headerPanel.Children.Add(new TextBlock
        {
            Text = NewKanizuProjectStrings.DialogSubtitle(language),
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69)),
        });
        headerBorder.Child = headerPanel;
        Grid.SetRow(headerBorder, 0);
        rootGrid.Children.Add(headerBorder);

        // Row 1: Scrollable form body
        ScrollViewer scroll = new()
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        StackPanel formBody = new()
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(18, 12, 18, 14),
        };

        // Initialization mode
        NewKanizuProjectInitializationMode defaultMode = StarterKitSettingsStore.ResolveDefaultInitializationMode(
            hasEditableActiveDocument,
            defaultTemplatePath);
        bool defaultCreateFromTemplate = defaultMode == NewKanizuProjectInitializationMode.CreateFromTemplate;
        (string initialStationName, bool initialEnableWorksharing) = StarterKitSettingsStore.ResolveInitialFieldDefaults(
            defaultMode,
            activeDocumentStaleSnapshot);

        Closing += (_, args) =>
        {
            if (_isGenerating)
            {
                args.Cancel = true;
            }
        };

        formBody.Children.Add(MakeSectionHeader(NewKanizuProjectStrings.ModeSectionLabel(language)));
        _createFromTemplateRadio = new RadioButton
        {
            Content = MakeWrappedText(NewKanizuProjectStrings.ModeCreateFromTemplateLabel(language)),
            Margin = new Thickness(0, 2, 0, 4),
            IsChecked = defaultCreateFromTemplate,
        };
        _initializeOpenDocRadio = new RadioButton
        {
            Content = MakeWrappedText(NewKanizuProjectStrings.ModeInitializeOpenDocumentLabel(language)),
            Margin = new Thickness(0, 0, 0, 8),
            IsEnabled = hasEditableActiveDocument,
            IsChecked = !defaultCreateFromTemplate && hasEditableActiveDocument,
        };
        _createFromTemplateRadio.Checked += (_, _) => UpdateControlStates();
        _initializeOpenDocRadio.Checked += (_, _) => UpdateControlStates();
        formBody.Children.Add(_createFromTemplateRadio);
        formBody.Children.Add(_initializeOpenDocRadio);

        // Template path row (responsive 3-column layout: path box * + Browse... + Generate Starter Kit…)
        formBody.Children.Add(MakeFieldLabel(NewKanizuProjectStrings.TemplatePathLabel(language)));
        Grid templateRow = new() { Margin = new Thickness(0, 0, 0, 6) };
        templateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        templateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        templateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        string initialTemplateText = defaultTemplatePath ?? string.Empty;
        _templatePathBox = new TextBox
        {
            Text = initialTemplateText,
            ToolTip = string.IsNullOrWhiteSpace(initialTemplateText) ? null : initialTemplateText,
            MinWidth = 140,
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        _templatePathBox.TextChanged += (_, _) =>
        {
            string current = _templatePathBox.Text?.Trim() ?? string.Empty;
            _templatePathBox.ToolTip = current.Length > 0 ? current : null;
        };

        _browseTemplateButton = new Button
        {
            Content = NewKanizuProjectStrings.BrowseLabel(language),
            Padding = new Thickness(10, 4, 10, 4),
            Margin = generateStarterKit != null ? new Thickness(0, 0, 6, 0) : new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _browseTemplateButton.Click += OnBrowseTemplate;

        _generateStarterKitButton = new Button
        {
            Content = NewKanizuProjectStrings.GenerateStarterKitButtonLabel(language),
            ToolTip = NewKanizuProjectStrings.GenerateStarterKitButtonTooltip(language),
            Padding = new Thickness(10, 4, 10, 4),
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.White,
            BorderBrush = accentBrush,
            Foreground = accentBrush,
            FontWeight = FontWeights.Medium,
            Visibility = generateStarterKit != null ? Visibility.Visible : Visibility.Collapsed,
        };
        _generateStarterKitButton.Click += OnGenerateStarterKit;

        Grid.SetColumn(_templatePathBox, 0);
        Grid.SetColumn(_browseTemplateButton, 1);
        Grid.SetColumn(_generateStarterKitButton, 2);
        templateRow.Children.Add(_templatePathBox);
        templateRow.Children.Add(_browseTemplateButton);
        templateRow.Children.Add(_generateStarterKitButton);
        formBody.Children.Add(templateRow);

        _starterKitStatusText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x15, 0x80, 0x3D)),
            Margin = new Thickness(0, 0, 0, 8),
            Visibility = Visibility.Collapsed,
        };
        formBody.Children.Add(_starterKitStatusText);

        // Station metadata
        formBody.Children.Add(MakeFieldLabel(NewKanizuProjectStrings.StationNameLabel(language)));
        _stationNameBox = MakeTextBox(initialStationName);
        formBody.Children.Add(_stationNameBox);

        _stationCodeBox = MakeTextBox(string.Empty, bottomMargin: 0);
        _buildingSlugBox = MakeTextBox(string.Empty, bottomMargin: 0);
        formBody.Children.Add(MakeTwoColumnFieldRow(
            NewKanizuProjectStrings.StationCodeLabel(language),
            _stationCodeBox,
            NewKanizuProjectStrings.BuildingSlugLabel(language),
            _buildingSlugBox,
            bottomMargin: 8));

        // Federation mode + HubModelId
        _federationModeCombo = new ComboBox { Padding = new Thickness(6, 4, 6, 4) };
        foreach (KanizuFederationMode mode in Enum.GetValues(typeof(KanizuFederationMode)))
        {
            _federationModeCombo.Items.Add(new ComboBoxItem
            {
                Content = NewKanizuProjectStrings.FormatFederationMode(mode, language),
                Tag = mode,
            });
        }

        _federationModeCombo.SelectedIndex = 0;
        _federationModeCombo.SelectionChanged += (_, _) => UpdateControlStates();

        _hubModelIdBox = MakeTextBox(string.Empty, bottomMargin: 0);
        formBody.Children.Add(MakeTwoColumnFieldRow(
            NewKanizuProjectStrings.FederationModeLabel(language),
            _federationModeCombo,
            NewKanizuProjectStrings.HubModelIdLabel(language),
            _hubModelIdBox,
            bottomMargin: 4));

        formBody.Children.Add(new TextBlock
        {
            Text = NewKanizuProjectStrings.FederationPersistenceNote(language),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
            Margin = new Thickness(0, 0, 0, 8),
        });

        // Levels text area (CSV lines: Name, Ordinal, ElevationM, ShortName)
        formBody.Children.Add(MakeFieldLabel(NewKanizuProjectStrings.LevelsSectionLabel(language)));
        _levelsBox = new TextBox
        {
            Text = NewKanizuProjectPlanner.FormatLevelsText(NewKanizuProjectOptions.DefaultLevels),
            AcceptsReturn = true,
            Height = 84,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas"),
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 0, 0, 10),
        };
        formBody.Children.Add(_levelsBox);

        // Worksets & views checkboxes
        _enableWorksharingBox = new CheckBox
        {
            Content = MakeWrappedText(NewKanizuProjectStrings.WorksharingCheckboxLabel(language)),
            Margin = new Thickness(0, 0, 0, 6),
            IsChecked = initialEnableWorksharing,
        };
        _createExportViewsBox = new CheckBox
        {
            Content = MakeWrappedText(NewKanizuProjectStrings.CreateExportViewsCheckboxLabel(language)),
            Margin = new Thickness(0, 0, 0, 4),
            IsChecked = true,
        };
        _createWorkingViewsBox = new CheckBox
        {
            Content = MakeWrappedText(NewKanizuProjectStrings.CreateWorkingViewsCheckboxLabel(language)),
            Margin = new Thickness(0, 0, 0, 4),
            IsChecked = true,
        };
        _createAreaViewsBox = new CheckBox
        {
            Content = MakeWrappedText(NewKanizuProjectStrings.CreateAreaViewsCheckboxLabel(language)),
            Margin = new Thickness(0, 0, 0, 6),
            IsChecked = true,
        };
        formBody.Children.Add(_enableWorksharingBox);
        formBody.Children.Add(_createExportViewsBox);
        formBody.Children.Add(_createWorkingViewsBox);
        formBody.Children.Add(_createAreaViewsBox);

        // Stale identity banner & explicit opt-in checkbox
        _staleBannerText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x34, 0x12)),
            Margin = new Thickness(0, 6, 0, 6),
            Visibility = Visibility.Collapsed,
        };
        _clearStaleIdentityBox = new CheckBox
        {
            Content = MakeWrappedText(NewKanizuProjectStrings.ClearStaleIdentityCheckboxLabel(language)),
            Margin = new Thickness(0, 0, 0, 6),
            Visibility = Visibility.Collapsed,
        };
        formBody.Children.Add(_staleBannerText);
        formBody.Children.Add(_clearStaleIdentityBox);

        scroll.Content = formBody;
        Grid.SetRow(scroll, 1);
        rootGrid.Children.Add(scroll);

        // Row 2: Pinned footer (validation summary + action buttons)
        Border footerBorder = new()
        {
            Background = Brushes.White,
            BorderBrush = dividerBrush,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(18, 12, 18, 14),
        };
        StackPanel footerPanel = new() { Orientation = Orientation.Vertical };

        // Validation error output (height-capped and scrollable so it can never push buttons off-screen)
        _validationText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C)),
            Margin = new Thickness(0, 0, 4, 0),
        };
        _validationScroll = new ScrollViewer
        {
            Content = _validationText,
            MaxHeight = 84,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 0, 0, 10),
            Visibility = Visibility.Collapsed,
        };
        footerPanel.Children.Add(_validationScroll);

        StackPanel buttons = new()
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        _cancelButton = new Button
        {
            Content = NewKanizuProjectStrings.CancelButtonLabel(language),
            Padding = new Thickness(16, 6, 16, 6),
            Margin = new Thickness(0, 0, 8, 0),
            MinWidth = 88,
            IsCancel = true,
        };
        _okButton = new Button
        {
            Content = NewKanizuProjectStrings.InitializeButtonLabel(language),
            Padding = new Thickness(18, 6, 18, 6),
            MinWidth = 128,
            Background = accentBrush,
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            IsDefault = true,
        };
        _okButton.Click += OnSubmit;
        buttons.Children.Add(_cancelButton);
        buttons.Children.Add(_okButton);
        footerPanel.Children.Add(buttons);

        footerBorder.Child = footerPanel;
        Grid.SetRow(footerBorder, 2);
        rootGrid.Children.Add(footerBorder);

        Content = rootGrid;
        UpdateControlStates();
    }

    public NewKanizuProjectOptions? SelectedOptions { get; private set; }

    private void UpdateControlStates()
    {
        bool busy = _isGenerating;
        bool createFromTemplate = _createFromTemplateRadio.IsChecked == true;

        _createFromTemplateRadio.IsEnabled = !busy;
        _initializeOpenDocRadio.IsEnabled = !busy && _hasEditableActiveDocument;
        _templatePathBox.IsEnabled = !busy && createFromTemplate;
        _browseTemplateButton.IsEnabled = !busy && createFromTemplate;
        _generateStarterKitButton.IsEnabled = !busy && _generateStarterKit != null;
        _okButton.IsEnabled = !busy;
        _cancelButton.IsEnabled = !busy;

        KanizuFederationMode fedMode = SelectedFederationMode();
        _hubModelIdBox.IsEnabled = !busy && fedMode == KanizuFederationMode.Spoke;

        _validationText.Text = string.Empty;
        _validationScroll.Visibility = Visibility.Collapsed;

        bool showStale = !createFromTemplate && _activeDocumentStaleSnapshot != null;
        if (showStale)
        {
            StaleIdentityReport report = NewKanizuProjectPlanner.InspectStaleIdentity(_activeDocumentStaleSnapshot);
            if (report.HasStaleIdentity || report.IsShowcaseModel)
            {
                _staleBannerText.Text = string.Join("\n", report.Findings.Select(f => f.GetMessage(_language)));
                _staleBannerText.Visibility = Visibility.Visible;
                _clearStaleIdentityBox.Visibility = report.IsShowcaseModel ? Visibility.Collapsed : Visibility.Visible;
                return;
            }
        }

        _staleBannerText.Visibility = Visibility.Collapsed;
        _clearStaleIdentityBox.Visibility = Visibility.Collapsed;
    }

    private void OnBrowseTemplate(object sender, RoutedEventArgs e)
    {
        if (_isGenerating)
        {
            return;
        }

        OpenFileDialog dlg = new()
        {
            Title = NewKanizuProjectStrings.TemplatePathLabel(_language),
            Filter = "Revit Project Template (*.rte)|*.rte|All files (*.*)|*.*",
            CheckFileExists = true,
        };

        string? initialDir = ResolveExistingBrowseInitialDirectory();
        if (!string.IsNullOrWhiteSpace(initialDir))
        {
            dlg.InitialDirectory = initialDir!;
        }

        if (dlg.ShowDialog(this) == true)
        {
            _templatePathBox.Text = dlg.FileName;
            _starterKitStatusText.Visibility = Visibility.Collapsed;
            _starterKitStatusText.Text = string.Empty;
        }
    }

    private void OnGenerateStarterKit(object sender, RoutedEventArgs e)
    {
        if (_isGenerating || _generateStarterKit is null)
        {
            return;
        }

        string? outputDirectory = PickStarterKitOutputDirectory(_defaultStarterKitOutputDirectory);
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            return;
        }

        Cursor? previousCursor = Mouse.OverrideCursor;
        StarterKitGenerationResult result;
        try
        {
            _isGenerating = true;
            UpdateControlStates();
            _starterKitStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69));
            _starterKitStatusText.Text = NewKanizuProjectStrings.GenerateStarterKitInProgressNote(_language);
            _starterKitStatusText.Visibility = Visibility.Visible;
            UpdateLayout();
            Mouse.OverrideCursor = Cursors.Wait;
            Dispatcher.Invoke(() => { }, DispatcherPriority.Render);

            result = _generateStarterKit(outputDirectory!)
                ?? StarterKitGenerationResult.Failure(
                    NewKanizuProjectStrings.FormatStarterKitGenerationFailedError(_language, "No result returned."));
        }
        catch (Exception ex)
        {
            result = StarterKitGenerationResult.Failure(
                NewKanizuProjectStrings.FormatStarterKitGenerationFailedError(_language, ex.Message));
        }
        finally
        {
            Mouse.OverrideCursor = previousCursor;
            _isGenerating = false;
        }

        if (result.Succeeded && !string.IsNullOrWhiteSpace(result.TemplatePath))
        {
            _templatePathBox.Text = result.TemplatePath!;
            _createFromTemplateRadio.IsChecked = true;
            UpdateControlStates();
            _starterKitStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x15, 0x80, 0x3D));
            _starterKitStatusText.Text = NewKanizuProjectStrings.FormatStarterKitGeneratedNote(
                _language,
                result.TemplateFileName,
                result.FamilyCount);
            _starterKitStatusText.Visibility = Visibility.Visible;
            return;
        }

        _starterKitStatusText.Visibility = Visibility.Collapsed;
        _starterKitStatusText.Text = string.Empty;
        UpdateControlStates();
        ShowValidationError(
            result.ErrorMessage
            ?? NewKanizuProjectStrings.FormatStarterKitGenerationFailedError(_language, "Unknown error."));
    }

    private string? PickStarterKitOutputDirectory(string? defaultDirectory)
    {
        List<string> createdDefaultDirectories = new();
        string initialPath = string.Empty;

        if (!string.IsNullOrWhiteSpace(defaultDirectory))
        {
            try
            {
                string fullDefault = Path.GetFullPath(defaultDirectory!.Trim());
                if (!Directory.Exists(fullDefault))
                {
                    CollectMissingDirectoryChain(fullDefault, createdDefaultDirectories);
                    Directory.CreateDirectory(fullDefault);
                }

                initialPath = fullDefault;
            }
            catch (Exception)
            {
                createdDefaultDirectories.Clear();
                initialPath = FindNearestExistingDirectory(defaultDirectory) ?? string.Empty;
            }
        }

        using WinForms.FolderBrowserDialog folderDialog = new()
        {
            Description = NewKanizuProjectStrings.GenerateStarterKitFolderPrompt(_language),
            ShowNewFolderButton = true,
            SelectedPath = initialPath,
        };

        IntPtr ownerHandle = new WindowInteropHelper(this).Handle;
        WinForms.DialogResult dialogResult = ownerHandle != IntPtr.Zero
            ? folderDialog.ShowDialog(new Win32WindowOwner(ownerHandle))
            : folderDialog.ShowDialog();

        if (dialogResult != WinForms.DialogResult.OK || string.IsNullOrWhiteSpace(folderDialog.SelectedPath))
        {
            CleanupEmptyDirectories(createdDefaultDirectories);
            return null;
        }

        string chosenPath = Path.GetFullPath(folderDialog.SelectedPath.Trim());
        if (createdDefaultDirectories.Count > 0 &&
            !string.Equals(chosenPath, initialPath, StringComparison.OrdinalIgnoreCase))
        {
            CleanupEmptyDirectories(createdDefaultDirectories);
        }

        return chosenPath;
    }

    private string? ResolveExistingBrowseInitialDirectory()
    {
        string currentPath = _templatePathBox.Text?.Trim() ?? string.Empty;
        if (currentPath.Length > 0)
        {
            string? currentDir = FindNearestExistingDirectory(currentPath);
            if (!string.IsNullOrWhiteSpace(currentDir))
            {
                return currentDir;
            }
        }

        return FindNearestExistingDirectory(_defaultStarterKitOutputDirectory);
    }

    private static string? FindNearestExistingDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            string current = Path.GetFullPath(path!.Trim());
            if (File.Exists(current))
            {
                current = Path.GetDirectoryName(current) ?? string.Empty;
            }

            while (!string.IsNullOrWhiteSpace(current))
            {
                if (Directory.Exists(current))
                {
                    return current;
                }

                string? parent = Path.GetDirectoryName(current);
                if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                current = parent ?? string.Empty;
            }
        }
        catch (Exception)
        {
            return null;
        }

        return null;
    }

    private static void CollectMissingDirectoryChain(string targetDirectory, List<string> missingDirs)
    {
        string? current = targetDirectory;
        while (!string.IsNullOrWhiteSpace(current) && !Directory.Exists(current))
        {
            missingDirs.Add(current!);
            string? parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = parent;
        }
    }

    private static void CleanupEmptyDirectories(IReadOnlyList<string> directories)
    {
        foreach (string dir in directories)
        {
            try
            {
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir);
                }
            }
            catch (Exception)
            {
                // Best-effort cleanup of empty pre-created directories.
            }
        }
    }

    private void OnSubmit(object sender, RoutedEventArgs e)
    {
        if (_isGenerating)
        {
            return;
        }

        if (!NewKanizuProjectPlanner.TryParseLevelsText(_levelsBox.Text, _language, out List<NewKanizuLevelSpec> levels, out string? parseError))
        {
            ShowValidationError(parseError!);
            return;
        }

        bool createFromTemplate = _createFromTemplateRadio.IsChecked == true;
        NewKanizuProjectOptions candidate = new()
        {
            StationName = _stationNameBox.Text?.Trim() ?? string.Empty,
            StationCode = string.IsNullOrWhiteSpace(_stationCodeBox.Text) ? null : _stationCodeBox.Text.Trim(),
            BuildingSlug = string.IsNullOrWhiteSpace(_buildingSlugBox.Text) ? null : _buildingSlugBox.Text.Trim(),
            ModelRole = ShowcaseExportGuard.AuthoringModelRole,
            FederationMode = SelectedFederationMode(),
            HubModelId = string.IsNullOrWhiteSpace(_hubModelIdBox.Text) ? null : _hubModelIdBox.Text.Trim(),
            Levels = levels,
            EnableWorksharing = _enableWorksharingBox.IsChecked == true,
            InitializationMode = createFromTemplate
                ? NewKanizuProjectInitializationMode.CreateFromTemplate
                : NewKanizuProjectInitializationMode.InitializeOpenDocument,
            TemplatePath = createFromTemplate ? _templatePathBox.Text?.Trim() : null,
            ClearStaleIdentity = _clearStaleIdentityBox.IsChecked == true,
            CreateExportPlanViews = _createExportViewsBox.IsChecked == true,
            CreateWorkingPlanViews = _createWorkingViewsBox.IsChecked == true,
            CreateAreaPlanViews = _createAreaViewsBox.IsChecked == true,
            Language = _language,
        };

        if (createFromTemplate && string.IsNullOrWhiteSpace(candidate.TemplatePath))
        {
            ShowValidationError(NewKanizuProjectStrings.Select(
                _language,
                "Select a Kanizu Starter Kit .rte template file.",
                "Kanizu スターターキットの .rte テンプレートファイルを選択してください。"));
            return;
        }

        NewKanizuProjectPlan plan = NewKanizuProjectPlanner.Plan(
            candidate,
            createFromTemplate ? null : _activeDocumentStaleSnapshot);

        if (!plan.IsValid)
        {
            ShowValidationError(string.Join("\n", plan.Errors.Select(err => "• " + err.GetMessage(_language))));
            return;
        }

        SelectedOptions = candidate;
        DialogResult = true;
        Close();
    }

    private void ShowValidationError(string text)
    {
        _validationText.Text = text;
        _validationScroll.Visibility = Visibility.Visible;
        _validationScroll.ScrollToTop();
    }

    private KanizuFederationMode SelectedFederationMode() =>
        _federationModeCombo.SelectedItem is ComboBoxItem { Tag: KanizuFederationMode mode }
            ? mode
            : KanizuFederationMode.Standalone;

    private static Grid MakeTwoColumnFieldRow(
        string leftLabel,
        UIElement leftControl,
        string rightLabel,
        UIElement rightControl,
        double bottomMargin)
    {
        Grid grid = new() { Margin = new Thickness(0, 0, 0, bottomMargin) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        TextBlock leftHeader = MakeFieldLabel(leftLabel);
        leftHeader.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetRow(leftHeader, 0);
        Grid.SetColumn(leftHeader, 0);
        grid.Children.Add(leftHeader);

        TextBlock rightHeader = MakeFieldLabel(rightLabel);
        rightHeader.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetRow(rightHeader, 0);
        Grid.SetColumn(rightHeader, 2);
        grid.Children.Add(rightHeader);

        Grid.SetRow(leftControl, 1);
        Grid.SetColumn(leftControl, 0);
        grid.Children.Add(leftControl);

        Grid.SetRow(rightControl, 1);
        Grid.SetColumn(rightControl, 2);
        grid.Children.Add(rightControl);

        return grid;
    }

    private static TextBlock MakeSectionHeader(string text) => new()
    {
        Text = text,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 4, 0, 4),
    };

    private static TextBlock MakeFieldLabel(string text) => new()
    {
        Text = text,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Foreground = new SolidColorBrush(Color.FromRgb(0x33, 0x41, 0x55)),
        Margin = new Thickness(0, 2, 0, 2),
    };

    private static TextBlock MakeWrappedText(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
    };

    private static TextBox MakeTextBox(string initialText, double bottomMargin = 8) => new()
    {
        Text = initialText,
        Padding = new Thickness(6, 4, 6, 4),
        Margin = new Thickness(0, 0, 0, bottomMargin),
    };

    private sealed class Win32WindowOwner : WinForms.IWin32Window
    {
        public Win32WindowOwner(IntPtr handle)
        {
            Handle = handle;
        }

        public IntPtr Handle { get; }
    }
}
