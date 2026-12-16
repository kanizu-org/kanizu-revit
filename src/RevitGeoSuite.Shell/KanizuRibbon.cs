using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitGeoSuite.FloorPlanExport.StarterKit;
using RevitGeoSuite.SharedUI.Localization;

namespace RevitGeoSuite.Shell;

/// <summary>
/// Builds <see cref="KanizuRibbonLayout"/> on the Kanizu Revit tab and keeps its labels and tooltips in
/// the UI language, with the earlier ribbon's command IDs on a hidden panel. The text and tooltip of the
/// visible Check button and of the Kanizu Sync face belong to the GIS standard notifier.
/// </summary>
internal sealed class KanizuRibbon
{
    private readonly List<(RibbonPanel Panel, RibbonPanelSpec Spec)> _panels = new();
    private readonly List<(RibbonItem Item, RibbonButtonSpec Spec, bool InMenu)> _items = new();
    private volatile bool _relabel;

    public static KanizuRibbon Instance { get; } = new();

    public PushButton? CheckButton { get; private set; }

    /// <summary>The Kanizu Sync face: the split's first item, which shows the station's round-trip word.</summary>
    public PushButton? SyncButton { get; private set; }

    public void Attach(UIControlledApplication application)
    {
        UiLanguage language = UiLocalizer.Instance.CurrentLanguage;
        foreach (RibbonPanelSpec spec in KanizuRibbonLayout.Panels)
        {
            try
            {
                AddPanel(application, spec, language);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"Failed to add the ribbon panel '{spec.Name}': {ex}");
            }
        }

        try
        {
            AddCompatibilityPanel(application, language);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to add the hidden '{KanizuRibbonLayout.CompatibilityPanelName}' panel for earlier shortcuts: {ex}");
        }

        UiLocalizer.Instance.PropertyChanged += OnLanguageChanged;
        application.Idling += OnIdling;
    }

    public void Detach(UIControlledApplication application)
    {
        UiLocalizer.Instance.PropertyChanged -= OnLanguageChanged;
        application.Idling -= OnIdling;
    }

    private void AddPanel(UIControlledApplication application, RibbonPanelSpec spec, UiLanguage language)
    {
        RibbonPanel panel = application.GetRibbonPanels(App.TabName).FirstOrDefault(existing => existing.Name == spec.Name)
            ?? application.CreateRibbonPanel(App.TabName, spec.Name);
        panel.Title = spec.Title.In(language);
        _panels.Add((panel, spec));

        for (int i = 0; i < spec.Jobs.Count; i++)
        {
            RibbonJobSpec job = spec.Jobs[i];
            try
            {
                if (i > 0)
                {
                    panel.AddSeparator();
                }

                if (job.Menu.Count == 0)
                {
                    Track(panel.AddItem(Data(job.Primary, language)), job.Primary);
                }
                else
                {
                    AddSplit(panel, job, language);
                }

                IList<RibbonItem>? stacked = job.Stack.Count switch
                {
                    0 => null,
                    2 => panel.AddStackedItems(Data(job.Stack[0], language), Data(job.Stack[1], language)),
                    3 => panel.AddStackedItems(Data(job.Stack[0], language), Data(job.Stack[1], language), Data(job.Stack[2], language)),
                    _ => throw new InvalidOperationException($"Revit stacks two or three buttons, not {job.Stack.Count}."),
                };
                for (int s = 0; s < (stacked?.Count ?? 0); s++)
                {
                    Track(stacked![s], job.Stack[s]);
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"Failed to add the ribbon button '{job.Primary.Id}' and its stack: {ex}");
            }
        }
    }

    // Revit draws a split's face from its first item, not from the split's own text and tooltip. With
    // IsSynchronizedWithCurrentItem off, the face stays on that item whichever item ran last, and opens the job itself.
    private void AddSplit(RibbonPanel panel, RibbonJobSpec job, UiLanguage language)
    {
        var data = new SplitButtonData(job.SplitId, job.Primary.Label.In(language))
        {
            ToolTip = job.Primary.ToolTip.In(language),
            Image = RibbonIconFactory.CreateSmall(job.Primary.Icon),
            LargeImage = RibbonIconFactory.CreateLarge(job.Primary.Icon),
        };
        var split = (SplitButton)panel.AddItem(data);
        split.IsSynchronizedWithCurrentItem = false;
        PushButton face = split.AddPushButton(Data(job.Primary, language));
        if (job.Primary.Id == KanizuRibbonLayout.SyncButtonId)
        {
            SyncButton = face;
        }
        else
        {
            _items.Add((face, job.Primary, false));
        }

        foreach (RibbonButtonSpec item in job.Menu)
        {
            PushButtonData itemData = Data(item, language);
            itemData.Text = MenuText(item, language);
            _items.Add((split.AddPushButton(itemData), item, true));
        }
    }

    // Registers the earlier ribbon's command IDs again on a hidden panel with the earlier name, so saved
    // shortcuts and PostCommand callers keep working without a second visible copy of any button.
    // A panel by that name that Kanizu did not create here is left alone: it may hold someone else's buttons.
    private void AddCompatibilityPanel(UIControlledApplication application, UiLanguage language)
    {
        string name = KanizuRibbonLayout.CompatibilityPanelName;
        if (application.GetRibbonPanels(App.TabName).Any(existing => existing.Name == name))
        {
            Trace.WriteLine($"A ribbon panel '{name}' already exists on '{App.TabName}'; earlier Kanizu shortcuts are not registered again.");
            return;
        }

        RibbonPanel panel = application.CreateRibbonPanel(App.TabName, name);

        // Hidden before anything is added, so a failure part way never shows a second copy of a button.
        panel.Visible = false;
        foreach (RibbonButtonSpec spec in KanizuRibbonLayout.CompatibilityButtons)
        {
            try
            {
                _items.Add((panel.AddItem(Data(spec, language)), spec, false));
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"Failed to register the earlier command ID for '{spec.Id}': {ex}");
            }
        }

        panel.Visible = false;
    }

    private void Track(RibbonItem item, RibbonButtonSpec spec)
    {
        if (spec.Id == KanizuRibbonLayout.CheckButtonId)
        {
            CheckButton = item as PushButton;
            return;
        }

        _items.Add((item, spec, false));
    }

    // A menu lists each item on one line; only a large button breaks its label in two.
    private static string MenuText(RibbonButtonSpec spec, UiLanguage language) => spec.Label.In(language).Replace("\n", " ");

    private static PushButtonData Data(RibbonButtonSpec spec, UiLanguage language)
    {
        Type command = Load(spec.Command);
        Type? availability = spec.Availability == null ? null : Load(spec.Availability);
        RibbonAvailabilityGuard.ValidateAssembly(spec.Id, command, availability);

        var data = new PushButtonData(spec.Id, spec.Label.In(language), command.Assembly.Location, command.FullName)
        {
            ToolTip = spec.ToolTip.In(language),
            Image = RibbonIconFactory.CreateSmall(spec.Icon),
            LargeImage = RibbonIconFactory.CreateLarge(spec.Icon),
        };
        if (availability != null)
        {
            data.AvailabilityClassName = availability.FullName;
        }

        return data;
    }

    private static Type Load(RibbonClass type)
    {
        Assembly home = type.AssemblyName switch
        {
            RibbonClass.ShellAssembly => typeof(KanizuRibbon).Assembly,
            RibbonClass.FloorPlanExportAssembly => typeof(NewKanizuProjectCommand).Assembly,
            _ => throw new InvalidOperationException($"Ribbon class {type.TypeName} names an unknown assembly {type.AssemblyName}."),
        };
        return home.GetType(type.TypeName, throwOnError: true)!;
    }

    // The language can change from the web shell's settings; Revit's ribbon is relabelled on the next idle.
    private void OnLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UiLocalizer.CurrentLanguage))
        {
            _relabel = true;
        }
    }

    private void OnIdling(object? sender, IdlingEventArgs e)
    {
        if (!_relabel)
        {
            return;
        }

        _relabel = false;
        UiLanguage language = UiLocalizer.Instance.CurrentLanguage;
        try
        {
            foreach ((RibbonPanel panel, RibbonPanelSpec spec) in _panels)
            {
                panel.Title = spec.Title.In(language);
            }

            foreach ((RibbonItem item, RibbonButtonSpec spec, bool inMenu) in _items)
            {
                item.ItemText = inMenu ? MenuText(spec, language) : spec.Label.In(language);
                item.ToolTip = spec.ToolTip.In(language);
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"Failed to relabel the Kanizu Revit ribbon: {ex}");
        }
    }
}
