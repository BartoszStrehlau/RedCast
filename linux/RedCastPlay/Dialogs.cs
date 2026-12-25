// RedCast Play (Linux) - small dialogs: stand-ins for the Windows MessageBox and the "Pick the game" form.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace RedCastPlay
{
    public static class Dialogs
    {
        // A message with OK (yesNo = false, returns true) or Yes / No (returns true for Yes).
        public static async Task<bool> Message(Window owner, string text, bool warning, bool yesNo)
        {
            Window dlg = NewDialog("RedCast Play", 420);
            bool answer = !yesNo;
            StackPanel root = new StackPanel { Margin = new Thickness(18), Spacing = 16 };
            StackPanel row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            row.Children.Add(new TextBlock
            {
                Text = warning ? "⚠" : "ℹ", FontSize = 26, VerticalAlignment = VerticalAlignment.Top,
                Foreground = warning ? Brushes.Orange : Brushes.SteelBlue
            });
            row.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 340, VerticalAlignment = VerticalAlignment.Center });
            root.Children.Add(row);
            StackPanel buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
            if (yesNo)
            {
                Button yes = new Button { Content = "Yes", MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
                Button no = new Button { Content = "No", MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center, IsDefault = true, IsCancel = true };
                yes.Click += delegate { answer = true; dlg.Close(); };
                no.Click += delegate { answer = false; dlg.Close(); };
                buttons.Children.Add(yes); buttons.Children.Add(no);
            }
            else
            {
                Button ok = new Button { Content = "OK", MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center, IsDefault = true, IsCancel = true };
                ok.Click += delegate { dlg.Close(); };
                buttons.Children.Add(ok);
            }
            root.Children.Add(buttons);
            dlg.Content = root;
            await dlg.ShowDialog(owner);
            return answer;
        }

        // The "Pick the game" list. refresh(done) reads the list again and calls done(list or null) on the UI thread.
        // Returns the chosen label, or null.
        public static async Task<string> PickApp(Window owner, List<AppEntry> apps, Action<Action<List<AppEntry>>> refresh)
        {
            Window dlg = NewDialog("Pick the game", 380);
            string chosen = null;
            ListBox lb = new ListBox { Height = 330 };
            Action<List<AppEntry>> fill = delegate(List<AppEntry> list)
            {
                List<string> labels = new List<string>();
                foreach (AppEntry e in list) labels.Add(e.Label);
                lb.ItemsSource = labels;
                if (labels.Count > 0) lb.SelectedIndex = 0;
            };
            fill(apps);
            Button ok = new Button { Content = "OK", MinWidth = 75, HorizontalContentAlignment = HorizontalAlignment.Center, IsDefault = true };
            Button cancel = new Button { Content = "Cancel", MinWidth = 75, HorizontalContentAlignment = HorizontalAlignment.Center, IsCancel = true };
            Button again = new Button { Content = "Refresh", MinWidth = 75, HorizontalContentAlignment = HorizontalAlignment.Center };
            ok.Click += delegate { chosen = lb.SelectedItem as string; dlg.Close(); };
            cancel.Click += delegate { dlg.Close(); };
            lb.DoubleTapped += delegate { if (lb.SelectedItem != null) { chosen = (string)lb.SelectedItem; dlg.Close(); } };
            again.Click += delegate
            {
                again.IsEnabled = false;
                refresh(delegate(List<AppEntry> r)
                {
                    again.IsEnabled = true;
                    if (r != null) fill(r);
                });
            };
            DockPanel buttons = new DockPanel { LastChildFill = false };
            DockPanel.SetDock(again, Dock.Left); buttons.Children.Add(again);
            DockPanel.SetDock(cancel, Dock.Right); buttons.Children.Add(cancel);
            ok.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(ok, Dock.Right); buttons.Children.Add(ok);
            StackPanel root = new StackPanel { Margin = new Thickness(10), Spacing = 10 };
            root.Children.Add(lb);
            root.Children.Add(buttons);
            dlg.Content = root;
            await dlg.ShowDialog(owner);
            return chosen;
        }

        // The "Which phone?" list, shown when several phones are ready. Returns the chosen connection name, or null.
        // giveUp() turning true (the panel is closing) closes the list as if it was cancelled.
        public static async Task<string> PickPhone(Window owner, List<PhoneEntry> phones, string current, Func<bool> giveUp)
        {
            Window dlg = NewDialog("Which phone?", 340);
            string chosen = null;
            DispatcherTimer watch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            watch.Tick += delegate { if (giveUp()) { chosen = null; dlg.Close(); } };
            dlg.Closed += delegate { watch.Stop(); };
            ListBox lb = new ListBox { Height = 120 };
            List<string> labels = new List<string>();
            foreach (PhoneEntry e in phones) labels.Add((e.Model.Length > 0 ? e.Model : "phone") + "  (" + e.Serial + ")");
            lb.ItemsSource = labels;
            lb.SelectedIndex = Math.Max(0, phones.FindIndex(delegate(PhoneEntry e) { return e.Serial == current; }));
            Button ok = new Button { Content = "OK", MinWidth = 75, HorizontalContentAlignment = HorizontalAlignment.Center, IsDefault = true };
            Button cancel = new Button { Content = "Cancel", MinWidth = 75, HorizontalContentAlignment = HorizontalAlignment.Center, IsCancel = true };
            ok.Click += delegate { if (lb.SelectedIndex >= 0) chosen = phones[lb.SelectedIndex].Serial; dlg.Close(); };
            cancel.Click += delegate { dlg.Close(); };
            lb.DoubleTapped += delegate { if (lb.SelectedIndex >= 0) { chosen = phones[lb.SelectedIndex].Serial; dlg.Close(); } };
            StackPanel buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(ok); buttons.Children.Add(cancel);
            StackPanel root = new StackPanel { Margin = new Thickness(10), Spacing = 10 };
            root.Children.Add(lb);
            root.Children.Add(buttons);
            dlg.Content = root;
            watch.Start();
            await dlg.ShowDialog(owner);
            return giveUp() ? null : chosen;
        }

        // The "Phone over Wi-Fi" window. request(kind, a, b, done) does the work and calls done(result text) on the UI thread.
        // kind: "switch" (phone on the cable now), "pair" (a = address:port, b = code), "connect" (a = address:port).
        // find(done) looks for phones that can be reached over Wi-Fi right now and calls done(list) on the UI thread.
        public static async Task Wifi(Window owner, string lastAddress, Action<string, string, string, Action<string>> request, Action<Action<List<PhoneEntry>>> find)
        {
            Window dlg = NewDialog("Phone over Wi-Fi", 460);
            StackPanel root = new StackPanel { Margin = new Thickness(14), Spacing = 8 };
            TextBlock result = new TextBlock { Text = "The phone and this PC have to be on the same Wi-Fi network.", TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold };
            List<Button> all = new List<Button>();
            StackPanel foundBox = new StackPanel { Spacing = 6 };
            Action<string, string, string> go = delegate(string kind, string a, string b)
            {
                foreach (Button x in all) x.IsEnabled = false;
                foundBox.IsEnabled = false;
                result.Text = "Working...";
                request(kind, a, b, delegate(string text)
                {
                    result.Text = text;
                    foreach (Button x in all) x.IsEnabled = true;
                    foundBox.IsEnabled = true;
                });
            };
            Func<string, TextBlock> head = delegate(string t) { return new TextBlock { Text = t, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) }; };
            Func<string, TextBlock> note = delegate(string t) { return new TextBlock { Text = t, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray, FontSize = 12 }; };

            // Phones this PC can reach right now, one button each: nothing to type, so it also works with a controller.
            root.Children.Add(head("Phones found on this network"));
            root.Children.Add(note("Phones that have Wireless debugging switched on (Developer options) and were paired with this PC before, and the address used last time."));
            Button search = new Button { Content = "Search again" };
            Action look = null;
            look = delegate
            {
                search.IsEnabled = false;
                foundBox.Children.Clear();
                foundBox.Children.Add(note("Searching..."));
                find(delegate(List<PhoneEntry> list)
                {
                    search.IsEnabled = true;
                    foundBox.Children.Clear();
                    if (list == null || list.Count == 0)
                    {
                        foundBox.Children.Add(note("None found. On the phone, switch on Developer options > Wireless debugging (it switches itself off when the phone restarts or leaves the Wi-Fi), then press Search again."));
                        return;
                    }
                    foreach (PhoneEntry e in list)
                    {
                        string endpoint = e.Serial;
                        Button b = new Button { Content = "Connect: " + (e.Model.Length > 0 ? e.Model : "phone") + "  (" + endpoint + ")" };
                        b.Click += delegate { go("connect", endpoint, ""); };
                        foundBox.Children.Add(b);
                    }
                });
            };
            search.Click += delegate { look(); };
            root.Children.Add(foundBox);
            root.Children.Add(search);
            dlg.Opened += delegate { look(); };

            root.Children.Add(head("1. Easiest: the phone is on the cable right now"));
            root.Children.Add(note("Switches the phone to Wi-Fi; you can unplug the cable afterwards. Lasts until the phone restarts."));
            Button sw = new Button { Content = "Switch this phone to Wi-Fi" };
            sw.Click += delegate { go("switch", "", ""); };
            root.Children.Add(sw); all.Add(sw);

            root.Children.Add(head("2. Connect again"));
            root.Children.Add(note("The address the phone had last time, or the one under Developer options > Wireless debugging > IP address & port."));
            TextBox addr = new TextBox { Text = lastAddress ?? "", Watermark = "192.168.1.5:5555", Width = 220 };
            Button con = new Button { Content = "Connect" };
            con.Click += delegate { go("connect", (addr.Text ?? "").Trim(), ""); };
            StackPanel r2 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            r2.Children.Add(addr); r2.Children.Add(con);
            root.Children.Add(r2); all.Add(con);

            root.Children.Add(head("3. No cable at all: pair once with a code"));
            root.Children.Add(note("On the phone: Developer options > Wireless debugging > Pair device with pairing code. Type the address and the six digits it shows, press Pair, then use step 2 with the address from the Wireless debugging screen."));
            TextBox paddr = new TextBox { Watermark = "192.168.1.5:37123", Width = 220 };
            TextBox code = new TextBox { Watermark = "123456", Width = 100, MaxLength = 6 };
            Button pair = new Button { Content = "Pair" };
            pair.Click += delegate { go("pair", (paddr.Text ?? "").Trim(), (code.Text ?? "").Trim()); };
            StackPanel r3 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            r3.Children.Add(paddr); r3.Children.Add(code); r3.Children.Add(pair);
            root.Children.Add(r3); all.Add(pair);

            root.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(70, 128, 128, 128)), Margin = new Thickness(0, 8, 0, 0) });
            root.Children.Add(result);
            Button close = new Button { Content = "Close", MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, IsCancel = true };
            close.Click += delegate { dlg.Close(); };
            root.Children.Add(close);
            dlg.Content = root;
            await dlg.ShowDialog(owner);
        }

        static Window NewDialog(string title, double width)
        {
            return new Window
            {
                Title = title, Width = width, SizeToContent = SizeToContent.Height, CanResize = false,
                ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
        }
    }
}
