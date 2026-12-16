using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RevitGeoSuite.FloorPlanExport.Core.StarterKit;
using RevitGeoSuite.SharedUI.Theme;

namespace RevitGeoSuite.FloorPlanExport.StarterKit;

/// <summary>
/// Clean, Kanizu-styled bilingual EN/JA WPF completion summary dialog shown after
/// <see cref="NewKanizuProjectCommand"/> finishes initializing a project.
/// Replaces the raw Revit <c>TaskDialog</c> with a structured, DPI-safe scrollable layout
/// and a pinned Close footer.
/// </summary>
public sealed class NewKanizuProjectResultDialog : Window
{
    public NewKanizuProjectResultDialog(
        NewKanizuProjectLanguage language,
        NewKanizuProjectResultSummary summary)
    {
        if (summary is null)
        {
            throw new ArgumentNullException(nameof(summary));
        }

        Rect workArea = SystemParameters.WorkArea;
        NewKanizuProjectDialogMetrics metrics = NewKanizuProjectDialogMetrics.ComputeResultDialogForWorkArea(
            workArea.Width,
            workArea.Height,
            hasWarnings: summary.Warnings.Count > 0);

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

        SolidColorBrush brandTeal = new(KanizuTokens.Primary);
        SolidColorBrush dividerBrush = new(Color.FromRgb(0xE2, 0xE8, 0xF0));
        SolidColorBrush primaryText = new(Color.FromRgb(0x0F, 0x17, 0x2A));
        SolidColorBrush secondaryText = new(Color.FromRgb(0x47, 0x55, 0x69));
        SolidColorBrush mutedLabel = new(Color.FromRgb(0x64, 0x74, 0x8B));

        // 3-row shell: pinned header (Auto) + scrollable body (*) + pinned Close footer (Auto).
        Grid rootGrid = new();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Row 0: Pinned header with title + status pill
        Border headerBorder = new()
        {
            Background = Brushes.White,
            BorderBrush = dividerBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 14, 18, 12),
        };
        Grid headerGrid = new();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        StackPanel titleStack = new()
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(0, 0, 12, 0),
        };
        titleStack.Children.Add(new TextBlock
        {
            Text = NewKanizuProjectStrings.CommandTitle(language),
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = brandTeal,
            Margin = new Thickness(0, 0, 0, 3),
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = NewKanizuProjectStrings.ResultSubtitle(language, summary.PostInitReady),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = secondaryText,
        });
        Grid.SetColumn(titleStack, 0);
        headerGrid.Children.Add(titleStack);

        Border statusPill = new()
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 4, 10, 4),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Background = summary.PostInitReady
                ? new SolidColorBrush(Color.FromRgb(0xEC, 0xFD, 0xF5))
                : new SolidColorBrush(Color.FromRgb(0xFF, 0xFB, 0xEB)),
            BorderBrush = summary.PostInitReady
                ? new SolidColorBrush(Color.FromRgb(0xA7, 0xF3, 0xD0))
                : new SolidColorBrush(Color.FromRgb(0xFD, 0xE6, 0x8A)),
            Child = new TextBlock
            {
                Text = NewKanizuProjectStrings.ResultStatusPillLabel(language, summary.PostInitReady),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = summary.PostInitReady
                    ? new SolidColorBrush(Color.FromRgb(0x06, 0x5F, 0x46))
                    : new SolidColorBrush(Color.FromRgb(0x92, 0x40, 0x0E)),
            },
        };
        Grid.SetColumn(statusPill, 1);
        headerGrid.Children.Add(statusPill);

        headerBorder.Child = headerGrid;
        Grid.SetRow(headerBorder, 0);
        rootGrid.Children.Add(headerBorder);

        // Row 1: Scrollable summary body
        ScrollViewer scroll = new()
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        StackPanel body = new()
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(18, 14, 18, 14),
        };

        // Summary card: ModelId, Role, Kit Version, Standard Version, Worksets, Created Views
        body.Children.Add(BuildSummaryCard(language, summary, dividerBrush, primaryText, mutedLabel));

        // Initialized Levels table card
        body.Children.Add(BuildLevelsCard(language, summary, dividerBrush, primaryText, secondaryText, mutedLabel));

        // Soft-amber Warnings card (only when warnings exist)
        if (summary.Warnings.Count > 0)
        {
            body.Children.Add(BuildWarningsCard(language, summary));
        }

        scroll.Content = body;
        Grid.SetRow(scroll, 1);
        rootGrid.Children.Add(scroll);

        // Row 2: Pinned Close footer
        Border footerBorder = new()
        {
            Background = Brushes.White,
            BorderBrush = dividerBrush,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(18, 12, 18, 14),
        };
        StackPanel buttons = new()
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        Button closeButton = new()
        {
            Content = NewKanizuProjectStrings.CloseButtonLabel(language),
            Padding = new Thickness(20, 6, 20, 6),
            MinWidth = 96,
            Background = brandTeal,
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            IsDefault = true,
            IsCancel = true,
        };
        closeButton.Click += (_, _) => Close();
        buttons.Children.Add(closeButton);

        footerBorder.Child = buttons;
        Grid.SetRow(footerBorder, 2);
        rootGrid.Children.Add(footerBorder);

        Content = rootGrid;
    }

    private static Border BuildSummaryCard(
        NewKanizuProjectLanguage language,
        NewKanizuProjectResultSummary summary,
        Brush dividerBrush,
        Brush primaryText,
        Brush mutedLabel)
    {
        StackPanel content = new() { Orientation = Orientation.Vertical };

        // ModelId row (read-only selectable monospace TextBox)
        content.Children.Add(MakeMutedLabel(NewKanizuProjectStrings.ResultModelIdLabel(language), mutedLabel));
        TextBox modelIdBox = new()
        {
            Text = summary.ModelId,
            IsReadOnly = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            Foreground = primaryText,
            Background = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9)),
            BorderBrush = dividerBrush,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 2, 0, 10),
        };
        content.Children.Add(modelIdBox);

        // 3-column metadata strip: Role | Kit Version | Standard Version
        Grid metaGrid = new() { Margin = new Thickness(0, 0, 0, 10) };
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        AddMetadataCell(metaGrid, 0, NewKanizuProjectStrings.ResultRoleLabel(language), summary.ModelRole, primaryText, mutedLabel);
        AddMetadataCell(metaGrid, 2, NewKanizuProjectStrings.ResultKitVersionLabel(language), summary.KitVersion, primaryText, mutedLabel);
        AddMetadataCell(
            metaGrid,
            4,
            NewKanizuProjectStrings.ResultStandardVersionLabel(language),
            "v" + summary.GisStandardVersion.ToString(CultureInfo.InvariantCulture),
            primaryText,
            mutedLabel);
        content.Children.Add(metaGrid);

        // Template Seed compact row (surfaces resolved seed path and Starter Kit vs. fallback generic)
        if (!string.IsNullOrWhiteSpace(summary.TemplateSeedSummary))
        {
            content.Children.Add(MakeKeyValueLine(
                NewKanizuProjectStrings.ResultTemplateSeedLabel(language),
                summary.TemplateSeedSummary!,
                primaryText,
                mutedLabel,
                bottomMargin: 6));
        }

        // Worksets & Created Views compact rows
        string worksetsText = summary.CreatedWorksets.Count > 0
            ? $"{summary.CreatedWorksets.Count} ({string.Join(", ", summary.CreatedWorksets)})"
            : NewKanizuProjectStrings.ResultNoneNonWorksharedLabel(language);
        content.Children.Add(MakeKeyValueLine(
            NewKanizuProjectStrings.ResultWorksetsLabel(language),
            worksetsText,
            primaryText,
            mutedLabel,
            bottomMargin: 6));

        string viewsText;
        if (summary.CreatedViews.Count == 0)
        {
            viewsText = NewKanizuProjectStrings.ResultNoneLabel(language);
        }
        else if (summary.CreatedViews.Count <= 12)
        {
            viewsText = $"{summary.CreatedViews.Count} ({string.Join(", ", summary.CreatedViews)})";
        }
        else
        {
            int remaining = summary.CreatedViews.Count - 12;
            viewsText = $"{summary.CreatedViews.Count} ({string.Join(", ", summary.CreatedViews.Take(12))}, +{remaining})";
        }

        content.Children.Add(MakeKeyValueLine(
            NewKanizuProjectStrings.ResultCreatedViewsLabel(language),
            viewsText,
            primaryText,
            mutedLabel,
            bottomMargin: 0));

        return MakeCard(content, dividerBrush, bottomMargin: 12);
    }

    private static Border BuildLevelsCard(
        NewKanizuProjectLanguage language,
        NewKanizuProjectResultSummary summary,
        Brush dividerBrush,
        Brush primaryText,
        Brush secondaryText,
        Brush mutedLabel)
    {
        StackPanel content = new() { Orientation = Orientation.Vertical };
        content.Children.Add(new TextBlock
        {
            Text = NewKanizuProjectStrings.ResultLevelsSectionHeader(language, summary.Levels.Count),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = primaryText,
            Margin = new Thickness(0, 0, 0, 8),
        });

        Grid table = new();
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Header row
        table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Border headerBg = new()
        {
            Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
            BorderBrush = dividerBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        Grid.SetRow(headerBg, 0);
        Grid.SetColumnSpan(headerBg, 4);
        table.Children.Add(headerBg);

        AddTableCell(table, 0, 0, NewKanizuProjectStrings.ResultLevelNameColumn(language), mutedLabel, FontWeights.SemiBold, new Thickness(6, 5, 6, 5));
        AddTableCell(table, 0, 1, NewKanizuProjectStrings.ResultOrdinalColumn(language), mutedLabel, FontWeights.SemiBold, new Thickness(6, 5, 6, 5));
        AddTableCell(table, 0, 2, NewKanizuProjectStrings.ResultElevationColumn(language), mutedLabel, FontWeights.SemiBold, new Thickness(6, 5, 6, 5));
        AddTableCell(table, 0, 3, NewKanizuProjectStrings.ResultLevelIdColumn(language), mutedLabel, FontWeights.SemiBold, new Thickness(6, 5, 6, 5));

        SolidColorBrush rowBorderBrush = new(Color.FromRgb(0xF1, 0xF5, 0xF9));
        for (int i = 0; i < summary.Levels.Count; i++)
        {
            NewKanizuProjectResultLevelSummary level = summary.Levels[i];
            int rowIndex = i + 1;
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            if (i < summary.Levels.Count - 1)
            {
                Border rowLine = new()
                {
                    BorderBrush = rowBorderBrush,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                };
                Grid.SetRow(rowLine, rowIndex);
                Grid.SetColumnSpan(rowLine, 4);
                table.Children.Add(rowLine);
            }

            AddTableCell(table, rowIndex, 0, level.LevelName, primaryText, FontWeights.SemiBold, new Thickness(6, 5, 6, 5));
            AddTableCell(table, rowIndex, 1, level.Ordinal.ToString(CultureInfo.InvariantCulture), secondaryText, FontWeights.Normal, new Thickness(6, 5, 6, 5));
            AddTableCell(
                table,
                rowIndex,
                2,
                string.Format(CultureInfo.InvariantCulture, "{0:0.00} m", level.ElevationMeters),
                secondaryText,
                FontWeights.Normal,
                new Thickness(6, 5, 6, 5));

            TextBox levelIdBox = new()
            {
                Text = level.LevelId,
                IsReadOnly = true,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11.5,
                Foreground = secondaryText,
                Padding = new Thickness(0),
                Margin = new Thickness(6, 5, 6, 5),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetRow(levelIdBox, rowIndex);
            Grid.SetColumn(levelIdBox, 3);
            table.Children.Add(levelIdBox);
        }

        content.Children.Add(table);
        return MakeCard(content, dividerBrush, bottomMargin: summary.Warnings.Count > 0 ? 12 : 0);
    }

    private static Border BuildWarningsCard(
        NewKanizuProjectLanguage language,
        NewKanizuProjectResultSummary summary)
    {
        SolidColorBrush amberHeading = new(Color.FromRgb(0x92, 0x40, 0x0E));
        SolidColorBrush amberBody = new(Color.FromRgb(0x78, 0x35, 0x0F));

        StackPanel content = new() { Orientation = Orientation.Vertical };
        content.Children.Add(new TextBlock
        {
            Text = NewKanizuProjectStrings.ResultWarningsHeader(language, summary.Warnings.Count),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = amberHeading,
            Margin = new Thickness(0, 0, 0, 6),
        });

        for (int i = 0; i < summary.Warnings.Count; i++)
        {
            Grid bulletRow = new()
            {
                Margin = new Thickness(0, i == 0 ? 0 : 4, 0, 0),
            };
            bulletRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            bulletRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            TextBlock bullet = new()
            {
                Text = "•",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = amberHeading,
                LineHeight = 19,
            };
            Grid.SetColumn(bullet, 0);
            bulletRow.Children.Add(bullet);

            TextBlock warningText = new()
            {
                Text = summary.Warnings[i],
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = amberBody,
                LineHeight = 19,
            };
            Grid.SetColumn(warningText, 1);
            bulletRow.Children.Add(warningText);

            content.Children.Add(bulletRow);
        }

        return new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xFB, 0xEB)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xFC, 0xD3, 0x4D)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 12, 14, 12),
            Child = content,
        };
    }

    private static Border MakeCard(UIElement child, Brush dividerBrush, double bottomMargin) => new()
    {
        Background = Brushes.White,
        BorderBrush = dividerBrush,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(14, 12, 14, 12),
        Margin = new Thickness(0, 0, 0, bottomMargin),
        Child = child,
    };

    private static TextBlock MakeMutedLabel(string text, Brush mutedLabel) => new()
    {
        Text = text,
        FontSize = 11,
        FontWeight = FontWeights.SemiBold,
        Foreground = mutedLabel,
    };

    private static void AddMetadataCell(
        Grid grid,
        int column,
        string label,
        string value,
        Brush primaryText,
        Brush mutedLabel)
    {
        StackPanel cell = new() { Orientation = Orientation.Vertical };
        cell.Children.Add(MakeMutedLabel(label, mutedLabel));
        cell.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = primaryText,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        });
        Grid.SetColumn(cell, column);
        grid.Children.Add(cell);
    }

    private static Grid MakeKeyValueLine(
        string label,
        string value,
        Brush primaryText,
        Brush mutedLabel,
        double bottomMargin)
    {
        Grid row = new() { Margin = new Thickness(0, 0, 0, bottomMargin) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(116) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        TextBlock keyBlock = new()
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = mutedLabel,
            Margin = new Thickness(0, 0, 8, 0),
        };
        Grid.SetColumn(keyBlock, 0);
        row.Children.Add(keyBlock);

        TextBlock valBlock = new()
        {
            Text = value,
            FontSize = 12,
            Foreground = primaryText,
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetColumn(valBlock, 1);
        row.Children.Add(valBlock);

        return row;
    }

    private static void AddTableCell(
        Grid table,
        int row,
        int col,
        string text,
        Brush foreground,
        FontWeight weight,
        Thickness margin)
    {
        TextBlock cell = new()
        {
            Text = text,
            FontSize = 12,
            FontWeight = weight,
            Foreground = foreground,
            Margin = margin,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetRow(cell, row);
        Grid.SetColumn(cell, col);
        table.Children.Add(cell);
    }
}
