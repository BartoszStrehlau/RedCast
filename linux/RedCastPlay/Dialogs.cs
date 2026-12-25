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
