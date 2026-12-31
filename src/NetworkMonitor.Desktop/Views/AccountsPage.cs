using System.Globalization;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Layout;
using NetworkMonitor.Core;

namespace NetworkMonitor.Desktop.Views;

/// <summary>For administrators: who may sign in, and what they may do.</summary>
public sealed class AccountsPage : UserControl
{
    private static readonly (Role Role, string Text)[] Roles =
    [
        (Role.Viewer, "Viewer: sees everything"), (Role.Operator, "Operator: also acknowledges alarms"),
        (Role.Engineer, "Engineer: also changes devices and alerts, and starts discovery"), (Role.Admin, "Admin: also manages accounts"),
    ];

    private readonly AppState _state;
    private readonly string _me;
    private readonly StackPanel _list = new() { Spacing = 2 };
    private readonly ContentControl _form = new();
    private readonly TextBlock _message = Ui.Text("", 13, Palette.Accent);
    private List<UserInfo> _users = [];

    public AccountsPage(AppState state, string me)
    {
        (_state, _me) = (state, me);
        var page = Ui.Column(Ui.Row(Ui.Text("Accounts", 20, bold: true), Ui.Button("Add account", () => Edit(null), primary: true)), _message, _form, Ui.Card(_list));
        page.Margin = new(5, 0);
        var width = new Grid { ColumnDefinitions = { new(GridLength.Star) { MaxWidth = 1000 } } };
        width.Children.Add(page);
        Content = new ScrollViewer { Content = width };
        _ = Load();
    }

    private Task Load() => AppState.Try(async () =>
    {
        _users = await _state.Client.GetUsersAsync();
        _list.Children.Clear();
        _list.Children.Add(Line(Ui.Text("Name", 12, Palette.Muted), Ui.Text("Role", 12, Palette.Muted), Ui.Text("Signs in with", 12, Palette.Muted), Ui.Text("Last sign-in", 12, Palette.Muted), new Panel()));
        foreach (var user in _users)
            _list.Children.Add(Line(Ui.Text(user.Name + (user.Name == _me ? " (you)" : ""), 13, bold: true),
                Ui.Text(user.Disabled ? "Blocked" : user.Locked ? $"{user.Role}, locked for some minutes" : user.Role.ToString(), 13, user.Disabled || user.Locked ? Palette.Down : Palette.Text),
                Ui.Text(user.Company ? "Company account" : "Password", 13, Palette.Muted),
                Ui.Text(user.LastLogin?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "Never", 13, Palette.Muted), Ui.Button("Edit", () => Edit(user))));
    }, text => _message.Text = text);

    private static Grid Line(params Control[] cells)
    {
        var grid = new Grid { ColumnDefinitions = new("2*,2*,*,*,56"), MinHeight = 34, ColumnSpacing = 8 };
        for (var i = 0; i < cells.Length; i++)
        {
            Grid.SetColumn(cells[i], i);
            grid.Children.Add(cells[i]);
        }
        return grid;
    }

    private void Edit(UserInfo? user)
    {
        _message.Text = "";
        var name = new TextBox { Text = user?.Name, IsEnabled = user is null };
        var role = Ui.Choice(Roles.Select(r => r.Text), r => r, Roles.First(r => r.Role == (user?.Role ?? Role.Viewer)).Text);
        var password = new TextBox();
        var blocked = new CheckBox { Content = "Blocked: cannot sign in", IsChecked = user?.Disabled ?? false };
        var problem = Ui.Text("", 13, Palette.Down);

        async Task Save()
        {
            var wanted = name.Text?.Trim() ?? "";
            problem.Text = wanted.Length == 0 ? "Enter a name."
                : user is null && _users.Any(u => u.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)) ? "An account with this name already exists."
                : user is null && string.IsNullOrEmpty(password.Text) ? "Enter a password, or let the app make one." : "";
            if (problem.Text.Length > 0) return;
            await AppState.Try(async () =>
            {
                await _state.Client.SaveUserAsync(wanted, new(string.IsNullOrEmpty(password.Text) ? null : password.Text, Roles[role.SelectedIndex].Role, blocked.IsChecked == true));
                Done((user is null ? $"The account {wanted} was added." : $"The account {wanted} was changed. Its owner has to sign in again.") + (string.IsNullOrEmpty(password.Text) ? ""
                    : $" The password is {password.Text} and is shown only now. Its owner can change it by clicking the name at the top right."));
            }, text => problem.Text = text);
        }

        var form = Ui.Column(Ui.Text(user is null ? "Add account" : $"Change {user.Name}", 15, bold: true));
        if (user is null) form.Children.Add(Ui.Field("Name", name));
        if (user?.Company == true) form.Children.Add(Ui.Text($"{user.Role}. The role and password come from the company sign-in.", 13, Palette.Muted));
        else
        {
            var make = new DockPanel();
            var button = Ui.Button("Make one", () => password.Text = RandomNumberGenerator.GetString("ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789", 16));
            button.Margin = new(6, 0, 0, 0);
            DockPanel.SetDock(button, Dock.Right);
            make.Children.AddRange([button, password]);
            Avalonia.Automation.AutomationProperties.SetName(password, "Password");
            form.Children.AddRange([Ui.Field("Role", role), Ui.Field(user is null ? "Password, at least 12 characters" : "New password. Leave it empty to keep the old one.", make)]);
        }
        if (user is not null) form.Children.Add(blocked);
        var buttons = Ui.Row(Ui.Button("Save account", () => _ = Save(), primary: true), Ui.Button("Cancel", () => _form.Content = null));
        if (user is not null && user.Name != _me) buttons.Children.Add(DeleteButton(user, text => problem.Text = text));
        form.Children.AddRange([buttons, problem]);
        form.HorizontalAlignment = HorizontalAlignment.Left;
        form.Width = 520;
        _form.Content = Ui.Card(form);
    }

    private Button DeleteButton(UserInfo user, Action<string> report)
    {
        // The second click confirms, because there is no way back.
        Button button = null!;
        button = Ui.Button("Delete", () =>
        {
            if (button.Content as string == "Delete") button.Content = "Click again to delete";
            else _ = AppState.Try(async () =>
            {
                await _state.Client.DeleteUserAsync(user.Name);
                Done($"The account {user.Name} was deleted.");
            }, report);
        });
        return button;
    }

    private void Done(string message)
    {
        _form.Content = null;
        _message.Text = message;
        _ = Load();
    }
}

/// <summary>Lets people with a password change it themselves.</summary>
public sealed class PasswordPage : UserControl
{
    public PasswordPage(AppState state, string me, Action close)
    {
        TextBox Secret() => new() { PasswordChar = '\u2022' };
        var (old, first, second, message) = (Secret(), Secret(), Secret(), Ui.Text("", 13, Palette.Accent));
        var form = Ui.Column(Ui.Text(me, 20, bold: true));
        if (state.CompanyAccount) form.Children.AddRange([Ui.Text("You signed in with your company account. Change its password there.", 13), Ui.Button("Back", close)]);
        else
            form.Children.AddRange([Ui.Field("Current password", old), Ui.Field("New password", first, "At least 12 characters"), Ui.Field("New password again", second),
                Ui.Row(Ui.Button("Change password", async () =>
                {
                    if (first.Text != second.Text) { message.Text = "The new passwords are not the same."; return; }
                    await AppState.Try(async () =>
                    {
                        await state.Client.ChangePasswordAsync(new(old.Text ?? "", first.Text ?? ""));
                        old.Text = first.Text = second.Text = "";
                        message.Text = "The password was changed. You were signed out everywhere else.";
                    }, text => message.Text = text);
                }, primary: true), Ui.Button("Back", close)), message]);
        form.Width = 420;
        form.HorizontalAlignment = HorizontalAlignment.Left;
        form.Margin = new(12);
        Content = new ScrollViewer { Content = form };
    }
}
