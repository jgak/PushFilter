// Application, fenêtre principale, éditeur de règle et icône de la zone de notification.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Media;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using WF = System.Windows.Forms;

[assembly: AssemblyTitle("PushFilter")]
[assembly: AssemblyDescription("Filtre les notifications affichées par Pushbullet")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace PushFilter
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            // Options réservées aux tests : --process=<nom> et --data=<dossier>.
            string process = Arg(args, "--process=") ?? "pushbullet_client";
            string data = Arg(args, "--data=") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PushFilter");
            string key = "PushFilter-" + process;
            bool first;
            using (var mutex = new Mutex(true, @"Local\" + key, out first))
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\" + key + "-show"))
            {
                if (!first) { show.Set(); return 0; }
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.Resources.MergedDictionaries.Add((ResourceDictionary)Res.Xaml("Styles.xaml"));
                var c = new Controller(app, new Store(data), process);
                ThreadPool.RegisterWaitForSingleObject(show, delegate { app.Dispatcher.BeginInvoke(new Action(c.ShowWindow)); }, null, -1, false);
                c.Start(!args.Contains("--tray"));
                app.Run();
                GC.KeepAlive(mutex);
            }
            return 0;
        }
        static string Arg(string[] args, string p)
        {
            string a = args.FirstOrDefault(x => x.StartsWith(p, StringComparison.Ordinal));
            return a == null ? null : a.Substring(p.Length);
        }
    }

    static class Res
    {
        public static Stream Open(string name) { return Assembly.GetExecutingAssembly().GetManifestResourceStream(name); }
        public static object Xaml(string name) { using (Stream s = Open(name)) return XamlReader.Load(s); }
    }

    class Controller
    {
        const int MaxHistory = 500;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        readonly Application app;
        readonly Store store;
        readonly Watcher watcher;
        readonly BrowserWatcher browser;
        readonly Settings settings;               // copie de l'interface
        volatile Settings live;                   // copie figée lue par le filtre
        volatile bool paused;
        bool connected, unreadable;
        string browserProblem;
        DateTime? resumeAt;
        readonly ObservableCollection<HistoryEntry> history;
        readonly DispatcherTimer resumeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        readonly DispatcherTimer saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        readonly WF.NotifyIcon tray = new WF.NotifyIcon();
        readonly System.Drawing.Icon iconOn, iconOff;
        WF.ToolStripMenuItem pauseItem, pauseHourItem;
        MainView view;

        public Controller(Application app, Store store, string process)
        {
            this.app = app; this.store = store;
            settings = store.LoadSettings();
            live = Store.Clone(settings);
            history = new ObservableCollection<HistoryEntry>(settings.KeepHistory ? store.LoadHistory() : new List<HistoryEntry>());
            iconOn = new System.Drawing.Icon(Res.Open("on.ico"), WF.SystemInformation.SmallIconSize);
            iconOff = new System.Drawing.Icon(Res.Open("off.ico"), WF.SystemInformation.SmallIconSize);
            watcher = new Watcher(process, Decide, delegate { return !paused && live.PreventFlash; });
            watcher.ConnectedChanged += c => app.Dispatcher.BeginInvoke(new Action(delegate { connected = c; Refresh(); }));
            browser = new BrowserWatcher(Decide, delegate { return !paused && live.FilterBrowser; });
            browser.Problem += p => app.Dispatcher.BeginInvoke(new Action(delegate { browserProblem = p; Refresh(); }));
            watcher.Unreadable += () => app.Dispatcher.BeginInvoke(new Action(delegate { unreadable = true; Refresh(); }));
        }

        public Settings Settings { get { return settings; } }
        public string BrowserProblem { get { return settings.FilterBrowser ? browserProblem : null; } }
        public ObservableCollection<HistoryEntry> History { get { return history; } }
        public bool Paused { get { return paused; } }
        public bool Connected { get { return connected; } }

        public void Start(bool showWindow)
        {
            var menu = new WF.ContextMenuStrip();
            menu.Items.Add("Ouvrir", null, delegate { ShowWindow(); }).Font = new System.Drawing.Font(menu.Font, System.Drawing.FontStyle.Bold);
            menu.Items.Add(new WF.ToolStripSeparator());
            pauseHourItem = new WF.ToolStripMenuItem("Pause pendant 1 heure", null, delegate { SetPause(true, TimeSpan.FromHours(1)); });
            pauseItem = new WF.ToolStripMenuItem("Mettre en pause", null, delegate { SetPause(!paused, null); });
            menu.Items.Add(pauseHourItem); menu.Items.Add(pauseItem);
            menu.Items.Add(new WF.ToolStripSeparator());
            menu.Items.Add("Quitter", null, delegate { Quit(); });
            tray.ContextMenuStrip = menu;
            tray.MouseClick += (s, e) => { if (e.Button == WF.MouseButtons.Left) ShowWindow(); };
            tray.Visible = true;
            resumeTimer.Tick += delegate { if (resumeAt.HasValue && DateTime.Now >= resumeAt.Value) SetPause(false, null); };
            saveTimer.Tick += delegate { saveTimer.Stop(); Flush(); };
            app.SessionEnding += delegate { Flush(); };
            Refresh();
            watcher.Start();
            browser.Start();
            if (showWindow) ShowWindow();
        }

        // Appelé depuis le fil de travail.
        Verdict Decide(Notification n)
        {
            Settings s = live;
            bool p = paused;
            Decision d = p ? new Decision() : Engine.Decide(s, n, DateTime.Now);
            var entry = new HistoryEntry
            {
                Time = DateTime.Now, N = n, Blocked = d.Block, RuleId = d.Rule == null ? null : d.Rule.Id,
                Reason = p ? "filtrage en pause" : d.Rule != null ? "règle : " + d.Rule.Name : "aucune règle"
            };
            app.Dispatcher.BeginInvoke(new Action(delegate { Record(entry); }));
            return new Verdict { Block = d.Block, Mode = s.BlockMode };
        }

        void Record(HistoryEntry e)
        {
            unreadable = false;
            history.Insert(0, e);
            while (history.Count > MaxHistory) history.RemoveAt(history.Count - 1);
            Rule r = settings.Rules.FirstOrDefault(x => x.Id == e.RuleId);
            if (r != null) r.Hits++;
            if (!e.Blocked && settings.PlaySound && e.N.Kind != Kind.Browser) PlaySound();
            if (!saveTimer.IsEnabled) saveTimer.Start();
            Refresh();
        }

        public void PlaySound()
        {
            try
            {
                if (settings.SoundFile.Length > 0 && File.Exists(settings.SoundFile)) new SoundPlayer(settings.SoundFile).Play();
                else SystemSounds.Asterisk.Play();
            }
            catch (InvalidOperationException) { SystemSounds.Asterisk.Play(); }
        }

        public void Apply() { live = Store.Clone(settings); Flush(); Refresh(); }

        void Flush()
        {
            try
            {
                store.SaveSettings(settings);
                if (settings.KeepHistory) store.SaveHistory(history); else store.DeleteHistory();
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                tray.ShowBalloonTip(5000, "PushFilter", "Réglages non enregistrés : " + ex.Message, WF.ToolTipIcon.Warning);
            }
        }

        public void Replace(Settings s)
        {
            settings.Rules = s.Rules; settings.DefaultAction = s.DefaultAction; settings.BlockMode = s.BlockMode;
            settings.PreventFlash = s.PreventFlash; settings.FilterBrowser = s.FilterBrowser; settings.KeepHistory = s.KeepHistory;
            settings.PlaySound = s.PlaySound; settings.SoundFile = s.SoundFile ?? "";
            Apply();
        }

        public void SetPause(bool on, TimeSpan? duration)
        {
            paused = on;
            resumeAt = on && duration.HasValue ? DateTime.Now + duration.Value : (DateTime?)null;
            resumeTimer.IsEnabled = resumeAt.HasValue;
            Refresh();
        }

        public string StatusText
        {
            get
            {
                if (paused) return resumeAt.HasValue ? "Filtrage en pause jusqu'à " + resumeAt.Value.ToString("HH:mm") : "Filtrage en pause";
                if (!connected) return "En attente de Pushbullet : il n'est pas lancé";
                if (unreadable) return "Une notification n'a pas pu être lue : elle a été affichée";
                return "Filtrage actif";
            }
        }

        void Refresh()
        {
            tray.Icon = paused || !connected ? iconOff : iconOn;
            string t = "PushFilter : " + StatusText;
            tray.Text = t.Length > 63 ? t.Substring(0, 62) + "…" : t;
            if (pauseItem != null) { pauseItem.Text = paused ? "Reprendre le filtrage" : "Mettre en pause"; pauseHourItem.Visible = !paused; }
            if (view != null) view.Refresh();
        }

        public void ShowWindow()
        {
            if (view == null)
            {
                view = new MainView(this);
                view.Window.Closing += (s, e) =>
                {
                    e.Cancel = true; view.Window.Hide();
                    if (settings.TrayTipShown) return;
                    settings.TrayTipShown = true; Flush();
                    tray.ShowBalloonTip(5000, "PushFilter continue de filtrer", "Cliquez sur l'icône pour rouvrir la fenêtre, clic droit pour quitter.", WF.ToolTipIcon.Info);
                };
            }
            view.Refresh();
            view.Window.Show();
            if (view.Window.WindowState == WindowState.Minimized) view.Window.WindowState = WindowState.Normal;
            view.Window.Activate();
        }

        void Quit() { watcher.Stop(); Flush(); tray.Visible = false; tray.Dispose(); app.Shutdown(); }

        static string RunValue { get { return "\"" + Assembly.GetExecutingAssembly().Location + "\" --tray"; } }
        public bool AutoStart
        {
            get { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("PushFilter") as string == RunValue; }
            set
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                    if (value) k.SetValue("PushFilter", RunValue); else k.DeleteValue("PushFilter", false);
            }
        }
    }

    class MainView
    {
        public readonly Window Window;
        readonly Controller c;
        readonly ListView rules, hist;
        readonly ICollectionView histView;
        bool loading;

        T F<T>(string n) where T : class { return (T)Window.FindName(n); }

        public MainView(Controller c)
        {
            this.c = c;
            Window = (Window)Res.Xaml("MainWindow.xaml");
            using (Stream s = Res.Open("on.ico")) Window.Icon = System.Windows.Media.Imaging.BitmapFrame.Create(s, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            rules = F<ListView>("RuleList"); hist = F<ListView>("HistoryList");

            Click("PauseButton", delegate { c.SetPause(!c.Paused, null); });
            Click("AddRule", delegate { Add(new Rule()); });
            Click("EditRule", delegate { Edit(); });
            Click("CopyRule", delegate
            {
                Rule r = Clone(Selected); r.Id = Guid.NewGuid().ToString("N"); r.Hits = 0; r.Name += " (copie)";
                c.Settings.Rules.Insert(rules.SelectedIndex + 1, r); Changed(r);
            });
            Click("DeleteRule", delegate
            {
                if (MessageBox.Show(Window, "Supprimer la règle « " + Selected.Name + " » ?", "PushFilter", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                int i = rules.SelectedIndex; c.Settings.Rules.RemoveAt(i);
                Changed(c.Settings.Rules.ElementAtOrDefault(Math.Min(i, c.Settings.Rules.Count - 1)));
            });
            Click("UpRule", delegate { Move(-1); });
            Click("DownRule", delegate { Move(1); });
            rules.SelectionChanged += delegate { Buttons(); };
            rules.MouseDoubleClick += (s, e) => { if (Inside<ListViewItem>(e) && !Inside<CheckBox>(e)) Edit(); };
            rules.KeyDown += (s, e) => { if (e.Key == Key.Enter) Edit(); };
            rules.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((s, e) => { if (e.OriginalSource is CheckBox) c.Apply(); }));
            Option("DefaultAllow", s => s.DefaultAction == RuleAction.Allow, (s, v) => { if (v) s.DefaultAction = RuleAction.Allow; });
            Option("DefaultBlock", s => s.DefaultAction == RuleAction.Block, (s, v) => { if (v) s.DefaultAction = RuleAction.Block; });

            histView = CollectionViewSource.GetDefaultView(c.History);
            histView.Filter = FilterHistory;
            hist.ItemsSource = histView;
            hist.SelectionChanged += delegate { Buttons(); };
            hist.MouseDoubleClick += (s, e) => { if (Inside<ListViewItem>(e)) FromHistory(); };
            F<ComboBox>("HistoryFilter").SelectionChanged += delegate { histView.Refresh(); };
            F<TextBox>("HistorySearch").TextChanged += delegate { histView.Refresh(); };
            Click("RuleFromHistory", delegate { FromHistory(); });
            Click("ClearHistory", delegate { c.History.Clear(); c.Apply(); });

            Option("ModeHide", s => s.BlockMode == BlockMode.Hide, (s, v) => { if (v) s.BlockMode = BlockMode.Hide; });
            Option("ModeClose", s => s.BlockMode == BlockMode.CloseLocal, (s, v) => { if (v) s.BlockMode = BlockMode.CloseLocal; });
            Option("ModeDismiss", s => s.BlockMode == BlockMode.DismissRemote, (s, v) => { if (v) s.BlockMode = BlockMode.DismissRemote; });
            Option("PreventFlash", s => s.PreventFlash, (s, v) => s.PreventFlash = v);
            Option("FilterBrowser", s => s.FilterBrowser, (s, v) => s.FilterBrowser = v);
            Option("PlaySound", s => s.PlaySound, (s, v) => s.PlaySound = v);
            Option("KeepHistory", s => s.KeepHistory, (s, v) => s.KeepHistory = v);
            Option("AutoStart", s => c.AutoStart, (s, v) => c.AutoStart = v);
            Click("BrowseSound", delegate
            {
                var d = new OpenFileDialog { Filter = "Sons WAV (*.wav)|*.wav" };
                if (d.ShowDialog(Window) == true) { c.Settings.SoundFile = d.FileName; c.Apply(); }
            });
            Click("DefaultSound", delegate { c.Settings.SoundFile = ""; c.Apply(); });
            Click("TestSound", delegate { c.PlaySound(); });
            Click("Export", delegate
            {
                var d = new SaveFileDialog { Filter = "Réglages (*.json)|*.json", FileName = "pushfilter.json" };
                if (d.ShowDialog(Window) == true) Try(() => Store.Export(c.Settings, d.FileName), "Export impossible");
            });
            Click("Import", delegate
            {
                var d = new OpenFileDialog { Filter = "Réglages (*.json)|*.json" };
                if (d.ShowDialog(Window) != true) return;
                if (MessageBox.Show(Window, "Remplacer les règles et les options actuelles ?", "PushFilter", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                Try(() => c.Replace(Store.FromText(File.ReadAllText(d.FileName))), "Ce fichier n'a pas pu être importé");
            });
        }

        void Try(Action a, string message)
        {
            try { a(); }
            catch (Exception ex) { MessageBox.Show(Window, message + " : " + ex.Message, "PushFilter", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }

        readonly List<Action> loaders = new List<Action>();
        void Option(string name, Func<Settings, bool> get, Action<Settings, bool> set)
        {
            var b = F<ToggleButton>(name);
            loaders.Add(() => b.IsChecked = get(c.Settings));
            b.Click += delegate { if (!loading) { set(c.Settings, b.IsChecked == true); c.Apply(); } };
        }
        void Click(string name, Action a) { F<Button>(name).Click += delegate { a(); }; }

        static bool Inside<T>(RoutedEventArgs e) where T : DependencyObject
        {
            var d = e.OriginalSource as DependencyObject;
            while (d != null && !(d is T)) d = d is Visual ? VisualTreeHelper.GetParent(d) : null;
            return d != null;
        }

        Rule Selected { get { return (Rule)rules.SelectedItem; } }
        static Rule Clone(Rule r) { var s = new Settings(); s.Rules.Add(r); return Store.Clone(s).Rules[0]; }

        void Changed(Rule select) { c.Apply(); rules.SelectedItem = select; if (select != null) rules.ScrollIntoView(select); Buttons(); }

        void Add(Rule draft)
        {
            Rule r = RuleView.Edit(Window, draft, c.History);
            if (r == null) return;
            // En tête : une nouvelle règle doit s'appliquer même si une règle plus large existe déjà.
            c.Settings.Rules.Insert(0, r);
            F<TabControl>("Tabs").SelectedIndex = 0;
            Changed(r);
        }
        void Edit()
        {
            if (Selected == null) return;
            int i = rules.SelectedIndex;
            Rule r = RuleView.Edit(Window, Clone(Selected), c.History);
            if (r == null) return;
            r.Hits = c.Settings.Rules[i].Hits;
            c.Settings.Rules[i] = r; Changed(r);
        }
        void Move(int by)
        {
            int i = rules.SelectedIndex, j = i + by;
            if (i < 0 || j < 0 || j >= c.Settings.Rules.Count) return;
            Rule r = c.Settings.Rules[i];
            c.Settings.Rules.RemoveAt(i); c.Settings.Rules.Insert(j, r); Changed(r);
        }
        void FromHistory()
        {
            var e = hist.SelectedItem as HistoryEntry;
            if (e == null) return;
            var r = new Rule { Name = e.N.App, KindFilter = (int)e.N.Kind, Action = e.Blocked ? RuleAction.Allow : RuleAction.Block };
            if (e.N.Kind == Kind.Phone || e.N.Kind == Kind.Channel) r.App = new Criterion { Op = Op.Equal, Value = e.N.App };
            // Pour une chaîne, le titre change à chaque message : le nom suffit.
            if (e.N.Kind == Kind.Channel) { Add(r); return; }
            // Un « ; » séparerait les valeurs : on garde la partie la plus longue.
            string title = e.N.Title.Split(';').Select(x => x.Trim()).OrderByDescending(x => x.Length).First();
            r.Title = new Criterion { Op = Op.Contains, Value = title };
            Add(r);
        }

        bool FilterHistory(object o)
        {
            var e = (HistoryEntry)o;
            int f = F<ComboBox>("HistoryFilter").SelectedIndex;
            if (f == 1 && e.Blocked || f == 2 && !e.Blocked) return false;
            string q = F<TextBox>("HistorySearch").Text.Replace(";", " ").Trim();
            return new Criterion { Value = q }.Matches(e.N.App + "\n" + e.N.Title + "\n" + e.N.Text);
        }

        void Buttons()
        {
            int i = rules.SelectedIndex, n = c.Settings.Rules.Count;
            foreach (string b in new[] { "EditRule", "CopyRule", "DeleteRule" }) F<Button>(b).IsEnabled = i >= 0;
            F<Button>("UpRule").IsEnabled = i > 0;
            F<Button>("DownRule").IsEnabled = i >= 0 && i < n - 1;
            F<Button>("RuleFromHistory").IsEnabled = hist.SelectedItem != null;
            F<Button>("ClearHistory").IsEnabled = c.History.Count > 0;
        }

        public void Refresh()
        {
            loading = true;
            foreach (Action a in loaders) a();
            loading = false;
            F<TextBlock>("Status").Text = c.StatusText;
            F<System.Windows.Shapes.Ellipse>("Dot").Fill = c.Paused ? Brushes.DarkOrange : c.Connected ? (Brush)Application.Current.Resources["Accent"] : Brushes.Gray;
            F<Button>("PauseButton").Content = c.Paused ? "Reprendre le filtrage" : "Mettre en pause";
            object sel = rules.SelectedItem;
            rules.ItemsSource = c.Settings.Rules.ToList();
            rules.SelectedItem = sel;
            F<TextBlock>("NoRules").Visibility = c.Settings.Rules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            F<TextBlock>("NoHistory").Visibility = c.History.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            F<TextBlock>("BrowserProblem").Text = c.BrowserProblem ?? "";
            F<TextBlock>("BrowserProblem").Visibility = c.BrowserProblem == null ? Visibility.Collapsed : Visibility.Visible;
            F<TextBox>("SoundFile").Text = c.Settings.SoundFile.Length > 0 ? c.Settings.SoundFile : "Son de Windows";
            F<StackPanel>("SoundPanel").IsEnabled = c.Settings.PlaySound;
            Buttons();
        }
    }

    class RuleView
    {
        static readonly string[] Fields = { "App", "Title", "Text", "Device", "Any" };
        readonly Window w;
        readonly Rule rule;
        readonly IList<HistoryEntry> history;
        T F<T>(string n) where T : class { return (T)w.FindName(n); }

        public static Rule Edit(Window owner, Rule r, IList<HistoryEntry> history)
        {
            var v = new RuleView(owner, r, history);
            return v.w.ShowDialog() == true ? v.rule : null;
        }

        static Criterion[] Criteria(Rule r) { return new[] { r.App, r.Title, r.Text, r.Device, r.Anywhere }; }

        RuleView(Window owner, Rule r, IList<HistoryEntry> history)
        {
            rule = r; this.history = history;
            w = (Window)Res.Xaml("RuleWindow.xaml");
            w.Owner = owner; w.Icon = owner.Icon;
            F<TextBox>("RuleName").Text = r.Name;
            F<RadioButton>(r.Action == RuleAction.Block ? "ActBlock" : "ActAllow").IsChecked = true;
            F<ComboBox>("KindBox").SelectedIndex = r.KindFilter + 1;
            Criterion[] cs = Criteria(r);
            for (int i = 0; i < Fields.Length; i++)
            {
                F<ComboBox>(Fields[i] + "Op").SelectedIndex = (int)cs[i].Op;
                F<TextBox>(Fields[i] + "Value").Text = cs[i].Value;
                F<ComboBox>(Fields[i] + "Op").SelectionChanged += delegate { Preview(); };
                F<TextBox>(Fields[i] + "Value").TextChanged += delegate { Preview(); };
            }
            F<CheckBox>("UseHours").IsChecked = r.UseHours;
            F<TextBox>("FromTime").Text = Labels.Time(r.FromMinute);
            F<TextBox>("ToTime").Text = Labels.Time(r.ToMinute);
            F<ComboBox>("KindBox").SelectionChanged += delegate { Preview(); };
            F<CheckBox>("UseHours").Click += delegate { Preview(); };
            F<TextBox>("FromTime").TextChanged += delegate { Preview(); };
            F<TextBox>("ToTime").TextChanged += delegate { Preview(); };
            F<Button>("Ok").Click += delegate
            {
                if (Read(rule) != null) return;
                string name = F<TextBox>("RuleName").Text.Trim();
                rule.Name = name.Length > 0 ? name : Shorten(rule.Summary);
                rule.Action = F<RadioButton>("ActBlock").IsChecked == true ? RuleAction.Block : RuleAction.Allow;
                w.DialogResult = true;
            };
            w.Loaded += delegate { F<TextBox>("RuleName").Focus(); };
            Preview();
        }

        static string Shorten(string s) { return s.Length > 60 ? s.Substring(0, 59) + "…" : s; }

        // Remplit la règle ; renvoie un message si une valeur est invalide.
        string Read(Rule r)
        {
            r.KindFilter = F<ComboBox>("KindBox").SelectedIndex - 1;
            Criterion[] cs = Criteria(r);
            for (int i = 0; i < Fields.Length; i++)
            {
                cs[i].Op = (Op)F<ComboBox>(Fields[i] + "Op").SelectedIndex;
                cs[i].Value = F<TextBox>(Fields[i] + "Value").Text;
                if (cs[i].Op == Op.Regex)
                    try { new Regex(cs[i].Value); }
                    catch (ArgumentException ex) { return "Expression régulière invalide : " + ex.Message; }
            }
            r.UseHours = F<CheckBox>("UseHours").IsChecked == true;
            int from, to;
            bool ok = Labels.TryTime(F<TextBox>("FromTime").Text, out from) & Labels.TryTime(F<TextBox>("ToTime").Text, out to);
            if (r.UseHours && !ok) return "Heure invalide : utilisez le format 22:30.";
            if (ok) { r.FromMinute = from; r.ToMinute = to; }
            return null;
        }

        void Preview()
        {
            var t = new Rule();
            string error = Read(t);
            var p = F<TextBlock>("Preview");
            F<Button>("Ok").IsEnabled = error == null;
            p.Foreground = error != null ? Brushes.Firebrick : (Brush)Application.Current.Resources["Muted"];
            if (error != null) { p.Text = error; return; }
            string all = t.KindFilter < 0 && Criteria(t).All(x => x.IsEmpty) ? "Aucune condition : cette règle s'applique à toutes les notifications. " : "";
            int n = history.Count(e => t.Matches(e.N, e.Time));
            p.Text = all + (history.Count == 0 ? "" : "Correspond à " + n + " notification" + (n > 1 ? "s" : "") + " sur les " + history.Count + " de l'historique.");
        }
    }
}
