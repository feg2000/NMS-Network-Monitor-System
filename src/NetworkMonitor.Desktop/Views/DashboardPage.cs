using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Layout;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Desktop.Controls;

namespace NetworkMonitor.Desktop.Views;

/// <summary>
/// A page that someone made in the app. While it is being edited, every step is saved at once and can be undone,
/// so nothing is lost by opening another page.
/// </summary>
public sealed class DashboardPage : UserControl, ILive
{
    private const string Earlier = "M15 4 L17 6 L11 12 L17 18 L15 20 L7 12 Z", Later = "M9 4 L7 6 L13 12 L7 18 L9 20 L17 12 Z",
        Pencil = "M4 16 L15 5 L19 9 L8 20 H4 Z M16.5 3.5 L18 2 L22 6 L20.5 7.5 Z", Cross = "M5 7 L7 5 L12 10 L17 5 L19 7 L14 12 L19 17 L17 19 L12 14 L7 19 L5 17 L10 12 Z";

    private readonly AppState _state;
    private readonly Action<ViewDef> _watch;
    private readonly Action<string?> _open;
    private readonly Stack<ViewDef> _undo = [];
    private SavedDashboard _saved;
    private Control? _form;
    private ILive? _content;
    private string _problem = "";
    private bool _saving;

    /// <param name="watch">Called with what is on the screen, so that its readings arrive.</param>
    /// <param name="open">Called with null when the page is gone.</param>
    public DashboardPage(AppState state, SavedDashboard saved, bool edit, Action<ViewDef> watch, Action<string?> open)
    {
        (_state, _saved, IsEditing, _watch, _open) = (state, saved, edit, watch, open);
        Build();
    }

    public bool IsEditing { get; private set; }
    public Guid Id => _saved.Id;
    public int Version => _saved.Version;

    public static ViewDef Copy(ViewDef view) => JsonSerializer.Deserialize<ViewDef>(JsonSerializer.Serialize(view, NmsJson.Options), NmsJson.Options)!;

    public void Refresh() => _content?.Refresh();

    private void Build()
    {
        Control body;
        if (_form is not null) body = _form;
        else if (_saved.View.Widgets.Count == 0)
        {
            var empty = Ui.Column(Ui.Text(IsEditing ? "This page is still empty. Add a chart, a list or the network diagram." : "This page is still empty.", 14, Palette.Muted));
            if (IsEditing) empty.Children.Add(Ui.Button("Add the first pane", () => EditPane(null), primary: true));
            empty.Margin = new(12, 30);
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            body = empty;
        }
        else
        {
            _saved.View.Id = _saved.Id.ToString();   // the heights that someone gave to the panes are kept by this id
            body = new Dashboard(_state, _saved.View, IsEditing ? Tools : null);
        }
        _content = body as ILive;

        if (_form?.Parent is Panel before) before.Children.Remove(_form);
        var page = new DockPanel();
        var head = Head();
        head.Margin = new(5, 0, 5, 4);
        DockPanel.SetDock(head, Dock.Top);
        page.Children.Add(head);
        if (_problem.Length > 0 && _form is null)
        {
            var problem = Ui.Text(_problem, 13, Palette.Down);
            problem.Margin = new(5, 0, 5, 4);
            DockPanel.SetDock(problem, Dock.Top);
            page.Children.Add(problem);
        }
        page.Children.Add(body);
        Content = page;
        if (_form is not PaneForm) _watch(_saved.View);
    }

    private DockPanel Head()
    {
        var note = !_saved.Shared ? "Only you see this page" : _saved.Owner == _state.User ? "Everyone sees this page"
            : $"Shared by {(_saved.Owner.Length > 0 ? _saved.Owner : "a former user")}";
        var buttons = Ui.Row();
        if (_form is null && IsEditing)
        {
            var undo = Ui.Button("Undo", () => _ = Undo());
            undo.IsEnabled = _undo.Count > 0;
            buttons.Children.AddRange([Ui.Button("Add pane", () => EditPane(null), primary: true), undo, Ui.Button("Name and sharing", Settings), Ui.Button("Done", () => Edit(false))]);
        }
        else if (_form is null && _saved.CanChange(_state.Role, _state.User)) buttons.Children.Add(Ui.Button("Edit", () => Edit(true)));
        DockPanel.SetDock(buttons, Dock.Right);
        var head = new DockPanel { MinHeight = 34 };
        head.Children.AddRange([buttons, Ui.Row(Ui.Text(_saved.Name, 18, bold: true), Ui.Text(note, 12, Palette.Muted))]);
        return head;
    }

    private void Edit(bool on)
    {
        (IsEditing, _problem) = (on, "");
        _undo.Clear();
        Build();
    }

    private void Show(Control? form)
    {
        (_form, _problem) = (form, "");
        Build();
    }

    private StackPanel Tools(WidgetDef widget)
    {
        var at = _saved.View.Widgets.IndexOf(widget);
        void Move(int by) => _ = Change(v => (v.Widgets[at], v.Widgets[at + by]) = (v.Widgets[at + by], v.Widgets[at]));
        var (earlier, later) = (Ui.IconButton("Move earlier", Earlier, () => Move(-1)), Ui.IconButton("Move later", Later, () => Move(1)));
        (earlier.IsEnabled, later.IsEnabled) = (at > 0, at < _saved.View.Widgets.Count - 1);
        var tools = Ui.Row(earlier, later, Ui.IconButton("Edit pane", Pencil, () => EditPane(widget)), Ui.IconButton("Remove pane", Cross, () => _ = Change(v => v.Widgets.RemoveAt(at))));
        tools.Spacing = 4;
        return tools;
    }

    private void EditPane(WidgetDef? widget)
    {
        var at = widget is null ? -1 : _saved.View.Widgets.IndexOf(widget);
        Show(new PaneForm(_state, widget, _saved.View.Columns, shown => _watch(new() { Widgets = [shown] }), async result =>
        {
            if (result is not null)
                return await Change(v =>
                {
                    if (at < 0) v.Widgets.Add(result);
                    else v.Widgets[at] = result;
                });
            Show(null);
            return null;
        }));
    }

    private void Settings() => Show(new DashboardForm(_state, _saved, async result =>
    {
        if (result is not null) return await Save(result);
        Show(null);
        return null;
    }, () => _open(null)));

    private async Task<string?> Change(Action<ViewDef> change)
    {
        var (before, view) = (_saved.View, Copy(_saved.View));
        change(view);
        if (await Save(_saved with { View = view }) is { } problem) return problem;
        _undo.Push(before);
        Build();
        return null;
    }

    private async Task Undo()
    {
        if (_undo.Count == 0 || await Save(_saved with { View = _undo.Peek() }) is not null) return;
        _undo.Pop();
        Build();
    }

    /// <summary>Saves and shows the result. Returns the problem, or null.</summary>
    private async Task<string?> Save(SavedDashboard wanted)
    {
        if (_saving) return "The last change is still being saved.";
        var problem = wanted.Problem();
        if (problem is null)
        {
            _saving = true;
            try
            {
                await _state.Client.SaveDashboardAsync(wanted);
                _form = null;
            }
            catch (ApiException ex) { problem = ex.Message; }
            try { await _state.LoadDashboardsAsync(); }
            catch (ApiException ex) { problem ??= ex.Message; }
            _saving = false;
        }

        // After a refusal, this can be what a colleague made of it.
        if (_state.Dashboards.FirstOrDefault(d => d.Id == _saved.Id) is { } now)
        {
            if (problem is not null && now.Version != _saved.Version) _undo.Clear();
            _saved = now;
        }
        _problem = problem ?? "";
        if (_form is null) Build();
        return problem;
    }
}

/// <summary>Name and sharing of a dashboard, for a new or an existing one.</summary>
public sealed class DashboardForm : UserControl
{
    private sealed record Start(string Name, ViewDef View);
    private const string OnlyMe = "Only me", Everyone = "Everyone";

    /// <param name="save">Called with the result, or with null for "Cancel". Returns a problem, or null.</param>
    /// <param name="deleted">Given for an existing dashboard.</param>
    public DashboardForm(AppState state, SavedDashboard? old, Func<SavedDashboard?, Task<string?>> save, Action? deleted = null)
    {
        var name = new TextBox { Text = old?.Name, MaxLength = SavedDashboard.MaxName, PlaceholderText = "For example: Server room" };
        List<Start> starts = [new("An empty page", new()),
            .. state.Config.Views.Where(v => v is { Type: ViewType.Dashboard, Columns: <= SavedDashboard.MaxColumns }).Select(v => new Start($"A copy of {(v.Name.Length > 0 ? v.Name : v.Id)}", v)),
            .. state.Dashboards.Select(d => new Start($"A copy of {d.Name}", d.View))];
        var start = Ui.Choice(starts, s => s.Name, starts[0]);
        var who = Ui.Choice([OnlyMe, Everyone], w => w, old?.Shared == true ? Everyone : OnlyMe);
        var problem = Ui.Text("", 13, Palette.Down);

        var form = Ui.Column(Ui.Text(old is null ? "New dashboard" : "Name and sharing", 20, bold: true), Ui.Field("Name", name));
        if (old is null) form.Children.Add(Ui.Field("Start with", start));
        form.Children.Add(state.Role >= Role.Engineer
            ? Ui.Field("Who sees it", who, "Engineers and administrators can change a page that everyone sees.") : Ui.Text("Only you will see it.", 13, Palette.Muted));
        var buttons = Ui.Row(Ui.Button(old is null ? "Create" : "Save", async () =>
        {
            var wanted = (old ?? new(Guid.NewGuid(), "", state.User, false, 0, DashboardPage.Copy(((Start)start.SelectedItem!).View)))
                with { Name = (name.Text ?? "").Trim(), Shared = who.SelectedItem as string == Everyone };
            problem.Text = wanted.Problem() ?? await save(wanted) ?? "";
        }, primary: true), Ui.Button("Cancel", () => _ = save(null)));
        if (old is not null)
        {
            var delete = new ContentControl();
            void Ask() => delete.Content = Ui.Button("Delete dashboard", () => delete.Content = Ui.Row(
                Ui.Text(old.Shared ? "Delete it for everyone?" : "Delete it for good?", 13), Ui.Button("Yes, delete", () => _ = AppState.Try(async () =>
                {
                    await state.Client.DeleteDashboardAsync(old.Id);
                    await state.LoadDashboardsAsync();
                    deleted?.Invoke();
                }, text => problem.Text = text)), Ui.Button("No", Ask)));
            Ask();
            buttons.Children.Add(delete);
        }
        form.Children.AddRange([buttons, problem]);
        form.Width = 440;
        form.HorizontalAlignment = HorizontalAlignment.Left;
        form.Margin = new(12);
        Content = new ScrollViewer { Content = form };
        name.AttachedToVisualTree += (_, _) => name.Focus();
    }
}
