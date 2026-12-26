// Modèle, moteur de règles et stockage. Aucun accès à l'interface ici.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace PushFilter
{
    public enum Kind { Phone = 0, Sms = 1, Push = 2, Channel = 3, Browser = 4 }
    public enum RuleAction { Block = 0, Allow = 1 }
    public enum Op { Contains = 0, NotContains = 1, Equal = 2, StartsWith = 3, Regex = 4 }
    // Hide : ferme la fenêtre comme le délai de Pushbullet ; CloseLocal : bouton X ; DismissRemote : bouton « Dismiss ».
    public enum BlockMode { Hide = 0, CloseLocal = 1, DismissRemote = 2 }

    public class Notification
    {
        public Kind Kind { get; set; }
        public string App { get; set; }
        public string Title { get; set; }
        public string Text { get; set; }
        public string Device { get; set; }

        public Notification() { App = Title = Text = Device = ""; }

        // Reconstitue les champs à partir de ce que Pushbullet affiche.
        public static Notification Parse(string title, string message, string context, string link, IList<string> buttons)
        {
            var n = new Notification();
            title = (title ?? "").Trim();
            context = (context ?? "").Trim();
            n.Text = (message ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(link)) n.Text = (n.Text + " " + link.Trim()).Trim();

            int at = context.LastIndexOf(" at ", StringComparison.Ordinal);
            if (at >= 0) n.Device = context.Substring(0, at).Trim();
            else if (!context.StartsWith("at ", StringComparison.Ordinal)) n.Device = context;

            string mute = buttons.FirstOrDefault(b => b.StartsWith("Mute ", StringComparison.Ordinal));
            string follow = buttons.FirstOrDefault(b => b.StartsWith("Unfollow ", StringComparison.Ordinal));
            bool phone = mute != null || buttons.Any(b => b == "Reply" || b.StartsWith("Android: ", StringComparison.Ordinal));

            if (context.StartsWith("SMS at ", StringComparison.Ordinal))
            {
                n.Kind = Kind.Sms; n.App = "SMS"; n.Device = ""; n.Title = title;
            }
            else if (follow != null)
            {
                // Le bouton porte le nom de la chaîne, même quand Pushbullet regroupe (« 3 - Nom de la chaîne »).
                n.Kind = Kind.Channel; n.App = follow.Substring(9).Trim(); n.Device = ""; n.Title = title;
            }
            else if (phone)
            {
                n.Kind = Kind.Phone;
                string app = mute != null ? mute.Substring(5).Trim() : "";
                if (app.Length == 0 || !title.StartsWith(app + ":", StringComparison.Ordinal))
                {
                    int colon = title.IndexOf(": ", StringComparison.Ordinal);
                    if (app.Length == 0) app = colon > 0 ? title.Substring(0, colon) : title.TrimEnd(':');
                }
                n.App = app;
                n.Title = title.StartsWith(app + ":", StringComparison.Ordinal) ? title.Substring(app.Length + 1).Trim() : title;
            }
            else
            {
                n.Kind = Kind.Push; n.App = "Pushbullet"; n.Title = title;
            }
            return n;
        }
    }

    public class Criterion
    {
        public Op Op { get; set; }
        public string Value { get; set; }
        public Criterion() { Value = ""; }

        [ScriptIgnore]
        public bool IsEmpty { get { return Values().Length == 0; } }

        string[] Values()
        {
            string v = Value ?? "";
            if (Op == Op.Regex) return v.Length == 0 ? new string[0] : new[] { v };
            return v.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
        }

        public bool Matches(string text)
        {
            string[] values = Values();
            if (values.Length == 0) return true;
            text = text ?? "";
            CompareInfo ci = CultureInfo.InvariantCulture.CompareInfo;
            const CompareOptions o = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
            switch (Op)
            {
                case Op.Contains: return values.Any(v => ci.IndexOf(text, v, o) >= 0);
                case Op.NotContains: return values.All(v => ci.IndexOf(text, v, o) < 0);
                case Op.Equal: return values.Any(v => ci.Compare(text.Trim(), v, o) == 0);
                case Op.StartsWith: return values.Any(v => ci.IsPrefix(text, v, o));
                default:
                    try { return Regex.IsMatch(text, values[0], RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)); }
                    catch (ArgumentException) { return false; }
                    catch (RegexMatchTimeoutException) { return false; }
            }
        }

        static readonly string[] Verbs = { "contient", "ne contient pas", "est", "commence par", "correspond à" };
        public string Describe(string field) { return field + " " + Verbs[(int)Op] + " « " + Value.Trim() + " »"; }
    }

    public class Rule
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public bool Enabled { get; set; }
        public RuleAction Action { get; set; }
        public int KindFilter { get; set; } // -1 : tous les types
        public Criterion App { get; set; }
        public Criterion Title { get; set; }
        public Criterion Text { get; set; }
        public Criterion Device { get; set; }
        public Criterion Anywhere { get; set; }
        public bool UseHours { get; set; }
        public int FromMinute { get; set; }
        public int ToMinute { get; set; }
        public int Hits { get; set; }

        public Rule()
        {
            Id = Guid.NewGuid().ToString("N"); Name = ""; Enabled = true; KindFilter = -1;
            App = new Criterion(); Title = new Criterion(); Text = new Criterion(); Device = new Criterion(); Anywhere = new Criterion();
            FromMinute = 22 * 60; ToMinute = 7 * 60;
        }

        public bool Matches(Notification n, DateTime now)
        {
            if (KindFilter >= 0 && (int)n.Kind != KindFilter) return false;
            if (UseHours && !InHours(now)) return false;
            return App.Matches(n.App) && Title.Matches(n.Title) && Text.Matches(n.Text) && Device.Matches(n.Device)
                && Anywhere.Matches(n.App + "\n" + n.Title + "\n" + n.Text);
        }

        // La plage peut passer minuit (22:00 à 07:00) ; bornes égales : toute la journée.
        public bool InHours(DateTime now)
        {
            int m = now.Hour * 60 + now.Minute;
            if (FromMinute == ToMinute) return true;
            return FromMinute < ToMinute ? m >= FromMinute && m < ToMinute : m >= FromMinute || m < ToMinute;
        }

        [ScriptIgnore]
        public string ActionLabel { get { return Action == RuleAction.Block ? "Bloquer" : "Afficher"; } }
        [ScriptIgnore]
        public string Summary
        {
            get
            {
                var p = new List<string>();
                if (KindFilter >= 0) p.Add(Labels.Kinds[KindFilter]);
                if (!App.IsEmpty) p.Add(App.Describe(KindFilter == (int)Kind.Channel ? "nom" : "application"));
                if (!Title.IsEmpty) p.Add(Title.Describe("titre"));
                if (!Text.IsEmpty) p.Add(Text.Describe("texte"));
                if (!Device.IsEmpty) p.Add(Device.Describe("appareil"));
                if (!Anywhere.IsEmpty) p.Add(Anywhere.Describe("n'importe où"));
                if (UseHours) p.Add("de " + Labels.Time(FromMinute) + " à " + Labels.Time(ToMinute));
                return p.Count == 0 ? "toutes les notifications" : string.Join(", ", p);
            }
        }
    }

    public static class Labels
    {
        public static readonly string[] Kinds = { "Téléphone", "SMS", "Push", "Chaîne", "Extension Firefox" };
        public static string Time(int m) { return (m / 60).ToString("00") + ":" + (m % 60).ToString("00"); }
        public static bool TryTime(string s, out int minutes)
        {
            minutes = 0;
            Match m = Regex.Match((s ?? "").Trim(), @"^(\d{1,2})(?:[:hH](\d{2})?)?$");
            if (!m.Success) return false;
            int h = int.Parse(m.Groups[1].Value), mn = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0;
            if (h > 23 || mn > 59) return false;
            minutes = h * 60 + mn;
            return true;
        }
    }

    public class Settings
    {
        public List<Rule> Rules { get; set; }
        public RuleAction DefaultAction { get; set; }
        public BlockMode BlockMode { get; set; }
        public bool PreventFlash { get; set; }
        public bool KeepHistory { get; set; }
        public bool PlaySound { get; set; }
        public string SoundFile { get; set; }
        public bool FilterBrowser { get; set; }
        public bool TrayTipShown { get; set; }

        public Settings() { Rules = new List<Rule>(); DefaultAction = RuleAction.Allow; PreventFlash = true; FilterBrowser = true; SoundFile = ""; }
    }

    public class Decision { public bool Block; public Rule Rule; }

    public static class Engine
    {
        // La première règle active qui correspond l'emporte.
        public static Decision Decide(Settings s, Notification n, DateTime now)
        {
            Rule r = s.Rules.FirstOrDefault(x => x.Enabled && x.Matches(n, now));
            // Firefox ne dit pas quelle extension parle : sans règle, on ne bloque jamais.
            RuleAction other = n.Kind == Kind.Browser ? RuleAction.Allow : s.DefaultAction;
            return new Decision { Rule = r, Block = (r == null ? other : r.Action) == RuleAction.Block };
        }
    }

    public class HistoryEntry
    {
        public DateTime Time { get; set; }
        public Notification N { get; set; }
        public bool Blocked { get; set; }
        public string Reason { get; set; }
        public string RuleId { get; set; }
        [ScriptIgnore]
        public string TimeLabel { get { return Time.Date == DateTime.Today ? Time.ToString("HH:mm:ss") : Time.ToString("dd/MM HH:mm"); } }
        [ScriptIgnore]
        public string Result { get { return Blocked ? "Bloquée" : "Affichée"; } }
    }

    public class Store
    {
        readonly string dir;
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };
        public Store(string dir) { this.dir = dir; Directory.CreateDirectory(dir); }
        string SettingsPath { get { return Path.Combine(dir, "settings.json"); } }
        string HistoryPath { get { return Path.Combine(dir, "history.json"); } }

        public static Settings Clone(Settings s) { return FromText(Json.Serialize(s)); }

        public static Settings FromText(string text)
        {
            Settings s = Json.Deserialize<Settings>(text);
            if (s == null) throw new InvalidDataException("Fichier vide");
            s.Rules = (s.Rules ?? new List<Rule>()).Where(r => r != null).ToList();
            foreach (Rule r in s.Rules)
            {
                r.App = r.App ?? new Criterion(); r.Title = r.Title ?? new Criterion(); r.Text = r.Text ?? new Criterion();
                r.Device = r.Device ?? new Criterion(); r.Anywhere = r.Anywhere ?? new Criterion();
            }
            return s;
        }

        public Settings LoadSettings()
        {
            if (!File.Exists(SettingsPath)) return new Settings();
            try { return FromText(File.ReadAllText(SettingsPath)); }
            catch (Exception)
            {
                // Fichier abîmé : on le garde de côté au lieu de l'écraser.
                File.Copy(SettingsPath, SettingsPath + ".illisible", true);
                return new Settings();
            }
        }
        public void SaveSettings(Settings s) { Write(SettingsPath, Json.Serialize(s)); }
        public static void Export(Settings s, string path) { Write(path, Json.Serialize(s)); }

        public List<HistoryEntry> LoadHistory()
        {
            try
            {
                if (File.Exists(HistoryPath))
                {
                    var l = Json.Deserialize<List<HistoryEntry>>(File.ReadAllText(HistoryPath));
                    foreach (HistoryEntry e in l) e.Time = e.Time.ToLocalTime();
                    return l;
                }
            }
            catch (Exception) { }
            return new List<HistoryEntry>();
        }
        public void SaveHistory(IEnumerable<HistoryEntry> h) { Write(HistoryPath, Json.Serialize(h.ToList())); }
        public void DeleteHistory() { if (File.Exists(HistoryPath)) File.Delete(HistoryPath); }

        static void Write(string path, string text)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
        }
    }
}
