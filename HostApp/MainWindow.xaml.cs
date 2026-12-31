using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CoSync.Protocol;
using CoSync.Server;

namespace CoSync.Host;

public sealed record UserRow(string Name, string Where, Brush Dot);

public partial class MainWindow : Window
{
    // Pinned to this app's version, so teammates get a package that speaks the same protocol as this server.
    static readonly string PackageUrl =
        "https://github.com/devvmonks-glitch/CoSync.git?path=/UnityPackage#v" + typeof(MainWindow).Assembly.GetName().Version!.ToString(3);

    static readonly Brush Green = new SolidColorBrush(Color.FromRgb(0x35, 0xB3, 0x5A));
    static readonly Brush Gray = new SolidColorBrush(Color.FromRgb(0x90, 0x90, 0x90));

    readonly HostServer server = new(HostServer.DefaultDataDir());
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    string lastInviteMessage = "";
    string shownUsers = "\0";
    int shownActivity = -1;
    bool busy, closing;

    public MainWindow()
    {
        InitializeComponent();
        DataDirBox.Text = server.DataDir;
        FirewallHint.Text = $"CoSync needs TCP port {server.Settings.Port}. Windows will ask for permission.";

        var addresses = Network.Addresses();
        AddressBox.ItemsSource = addresses;
        if (server.Settings.Address.Length == 0 && addresses.Count > 0)
        {
            server.Settings.Address = addresses[0].Address;
            server.SaveSettings();
        }
        var current = addresses.FirstOrDefault(a => a.Address == server.Settings.Address);
        if (current != null) AddressBox.SelectedItem = current;
        else AddressBox.Text = server.Settings.Address;
        ThisPcBox.IsChecked = server.Users().Count == 0;

        timer.Tick += (_, _) => Refresh();
        timer.Start();
        Loaded += async (_, _) =>
        {
            Refresh();
            await StartAsync();
            FingerprintBox.Text = ServerTls.Pretty(server.Fingerprint);
            await CheckFirewallAsync();
        };
    }

    async Task StartAsync()
    {
        busy = true;
        Refresh();
        try { await server.StartAsync(); }
        catch (IOException)
        {
            MessageBox.Show(this, $"Port {server.Settings.Port} is already in use. Another CoSync server may be running on this PC. Close it, then click Start.",
                "Couldn't start", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { busy = false; }
        Refresh();
    }

    async void OnStartStop(object sender, RoutedEventArgs e)
    {
        if (!server.IsRunning)
        {
            await StartAsync();
            return;
        }
        if (!ConfirmStop("Stop the server?")) return;
        busy = true;
        Refresh();
        try { await server.StopAsync(); } finally { busy = false; }
        Refresh();
    }

    bool ConfirmStop(string title)
    {
        int online = server.Online().Count;
        return online == 0 || MessageBox.Show(this, $"{online} {(online == 1 ? "person is" : "people are")} connected. They'll be disconnected and can't sync until you start it again.",
            title, MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;
    }

    protected override async void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (closing || !server.IsRunning) return;
        e.Cancel = true;
        if (!ConfirmStop("Close CoSync Host?")) return;
        closing = true;
        IsEnabled = false;
        await server.StopAsync();
        Close();
    }

    void Refresh()
    {
        bool on = server.IsRunning;
        var online = server.Online();
        StatusDot.Fill = on ? Green : Gray;
        StatusText.Text = busy ? (on ? "Stopping…" : "Starting…") : on ? "Server is running" : "Server is stopped";
        StatusDetail.Text = on ? $"{online.Count} online. Keep this window open while your team works." : "Your team can't sync until you start it.";
        StartStop.Content = on ? "Stop" : "Start";
        StartStop.IsEnabled = !busy;
        AddressHint.Text = HintFor(server.Settings.Address);

        var users = server.Users();
        var key = string.Join("\n", users.Select(u => u + "\t" + (online.TryGetValue(u, out var s) ? "on " + s : "off")));
        if (key != shownUsers)
        {
            shownUsers = key;
            UserList.ItemsSource = users.Select(u => online.TryGetValue(u, out var scene)
                ? new UserRow(u, scene.Length > 0 ? $"   online, in {scene}" : "   online", Green)
                : new UserRow(u, "   offline", Gray)).ToList();
            NoUsers.Visibility = users.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        var lines = server.Activity.ToArray();
        var hash = HashCode.Combine(lines.Length, lines.LastOrDefault());
        if (hash != shownActivity)
        {
            shownActivity = hash;
            ActivityBox.Text = lines.Length == 0 ? "Nothing yet." : string.Join("\n", lines);
            ActivityBox.ScrollToEnd();
        }
    }

    string HintFor(string address)
    {
        var match = Network.IsVpnLabel((AddressBox.SelectedItem as AddressOption)?.Label);
        if (address.Length == 0) return "Install Radmin VPN, or type your address.";
        if (match) return "Everyone needs to be on the same VPN network as you.";
        if (Network.IsPrivate(address)) return "Only works for people on the same network as this PC. For anyone else, use Radmin VPN or port forwarding.";
        return $"Your router must forward TCP port {server.Settings.Port} to this PC. Anyone on the internet can reach a forwarded port, so a VPN is safer.";
    }

    void OnAddressPicked(object sender, SelectionChangedEventArgs e)
    {
        if (AddressBox.SelectedItem is AddressOption option) SetAddress(option.Address);
    }

    void OnAddressEdited(object sender, KeyboardFocusChangedEventArgs e) => ReadAddress();

    /// <returns>False, after telling the user, when what they typed can't be an address.</returns>
    bool ReadAddress()
    {
        if (AddressBox.SelectedItem is AddressOption option && AddressBox.Text == option.ToString())
        {
            SetAddress(option.Address);
            return true;
        }
        var text = AddressBox.Text.Trim();
        if (Uri.CheckHostName(text) == UriHostNameType.Unknown)
        {
            AddressHint.Text = "That isn't an address. Use something like 26.12.34.56 or myserver.example.com, without wss:// or a port.";
            return false;
        }
        SetAddress(text);
        return true;
    }

    void SetAddress(string address)
    {
        if (server.Settings.Address == address) return;
        server.Settings.Address = address;
        server.SaveSettings();
        Refresh();
    }

    async void OnPublicAddress(object sender, RoutedEventArgs e)
    {
        PublicButton.IsEnabled = false;
        try
        {
            var address = await Network.PublicAddressAsync();
            AddressBox.SelectedItem = null;
            AddressBox.Text = address;
            SetAddress(address);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException)
        {
            AddressHint.Text = "Couldn't look up your public IP. Check your internet connection, or type it in.";
        }
        finally { PublicButton.IsEnabled = true; }
    }

    void OnAdd(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (name.Length == 0)
        {
            NameBox.Focus();
            return;
        }
        bool thisPc = ThisPcBox.IsChecked == true;
        if (!thisPc && !ReadAddress())
        {
            AddressBox.Focus();
            return;
        }
        try { ShowInvite(name, server.AddUser(name, thisPc), thisPc); }
        catch (UserAdmin.UserException)
        {
            MessageBox.Show(this, $"{name} is already on the list. Use New invite next to their name.", "CoSync Host");
            return;
        }
        NameBox.Clear();
        ThisPcBox.IsChecked = false;
        Refresh();
    }

    void OnNewInvite(object sender, RoutedEventArgs e)
    {
        var name = ((UserRow)((FrameworkElement)sender).DataContext).Name;
        var answer = MessageBox.Show(this, $"{name}'s old invite will stop working.\n\nDoes {name} use Unity on this PC?", $"New invite for {name}",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer == MessageBoxResult.Cancel) return;
        bool thisPc = answer == MessageBoxResult.Yes;
        if (!thisPc && !ReadAddress())
        {
            AddressBox.Focus();
            return;
        }
        ShowInvite(name, server.RenewInvite(name, thisPc), thisPc);
        Refresh();
    }

    void OnRemove(object sender, RoutedEventArgs e)
    {
        var name = ((UserRow)((FrameworkElement)sender).DataContext).Name;
        if (MessageBox.Show(this, $"{name} will be disconnected and their invite will stop working. They keep the project files they already downloaded.",
                $"Remove {name}?", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        server.RemoveUser(name);
        InviteCard.Visibility = Visibility.Collapsed;
        Refresh();
    }

    void ShowInvite(string name, Invite invite, bool thisPc)
    {
        lastInviteMessage = thisPc
            ? invite.Encode()
            : $"""
               Join my Unity project with CoSync:
               1. Make a new Unity project (same Unity version as mine) and delete everything in its Assets folder.
               2. Window > Package Manager > + > Install package from git URL: {PackageUrl}
               3. Copy this whole message, then in Unity click Window > CoSync > Paste invite.

               {invite.Encode()}
               """;
        InviteCard.Visibility = Visibility.Visible;
        InviteText.Text = Copy(lastInviteMessage)
            ? thisPc ? "Your invite is copied. In Unity, open Window > CoSync and click Paste invite."
                     : $"{name}'s invite is copied. Send it to them privately: anyone who has it can join as {name}."
            : "The invite is ready, but another app is using the clipboard. Click Copy again.";
    }

    static bool Copy(string text)
    {
        try
        {
            Clipboard.SetDataObject(text, true);
            return true;
        }
        catch (System.Runtime.InteropServices.COMException) { return false; }
    }

    void OnCopyAgain(object sender, RoutedEventArgs e)
    {
        if (Copy(lastInviteMessage)) InviteText.Text = "Copied. Send it privately: it works like a password.";
    }

    void OnCopyPackageUrl(object sender, RoutedEventArgs e) => Copy(PackageUrl);

    void OnOpenData(object sender, RoutedEventArgs e) => Process.Start("explorer.exe", $"\"{server.DataDir}\"");

    async Task CheckFirewallAsync() =>
        FirewallCard.Visibility = await Network.FirewallRuleExistsAsync(server.Settings.Port) ? Visibility.Collapsed : Visibility.Visible;

    async void OnFirewall(object sender, RoutedEventArgs e)
    {
        if (await Network.AddFirewallRuleAsync(server.Settings.Port)) await CheckFirewallAsync();
    }
}
