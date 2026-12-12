using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KspTest.Runner
{
    /// <summary>
    ///     KSP instances made for a set of mods: CKAN identifiers ("Id" or "Id=version"), and local mods (the path of a
    ///     GameData/ModName folder: built from source, or not on CKAN).  An instance is a stock game from the settings'
    ///     gameSource with the CKAN mods and what they depend on installed by CKAN, one per mod set (a local mod by its
    ///     folder name, as a CKAN mod goes by its identifier) and source game build, in a folder of the settings' instances
    ///     named for its mods and a hash (stock-1a2b3c4d, MechJeb2-5e6f7a8b, ...).  The local mods themselves are copied in
    ///     by each run (<see cref="Deployer.LocalMods" />), so it has their latest build.  One that exists and finished
    ///     installing is reused until CKAN has newer versions of its mods (<see cref="Newer" />, checked at most every
    ///     ckanCheckHours): then it is made again beside it, name-v2, -v3, ..., as CI makes its instances new each run.
    ///     Making one is locked per instance, so test processes asking for the same set at once make it once.
    /// </summary>
    public sealed class InstanceManager
    {
        public const string ManifestName = "KspTest-instance.json";

        private readonly UserSettings _settings;

        public InstanceManager(UserSettings settings)
        {
            if (settings.GameSource == null || settings.Instances == null)
                throw new InvalidOperationException("no KSP install or instances folder to make instances with: " + Setup.Hint);
            _settings = settings;
        }

        public string Root => Path.GetFullPath(_settings.Instances!);

        /// <summary>The instance for these mods (CKAN identifiers, and local mods as paths): made if there is none yet.</summary>
        public KspInstall Ensure(IEnumerable<string> mods, Action<string> log)
        {
            List<string> all = mods.ToList();
            List<string> set = Normalize(all.Where(m => !IsLocal(m)));
            List<string> local = Normalize(all.Where(IsLocal).Select(LocalName));
            var source = new KspInstall(_settings.GameSource!);
            if (!source.Exists)
                throw new FileNotFoundException($"no KSP at {source.Root} (gameSource; {Setup.Hint})");
            string build = GameBuild(source);
            string name = Name(set, local, build, source);
            string dir = Path.Combine(Root, name);
            Directory.CreateDirectory(Root);

            using (FileMutex.Acquire(Path.Combine(Root, name + ".lock"), $"another process making instance {name}", TimeSpan.FromHours(3), log))
            {
                // an instance made before the names lost their "+": renamed, not made again
                string legacy = Path.Combine(Root, Name(set, local, build, source, legacy: true));
                if (legacy != dir && !Directory.Exists(dir) && InstanceInfo.Load(legacy) is InstanceInfo old && old.Ready)
                {
                    log($"instance {name}: renaming {Path.GetFileName(legacy)}");
                    Directory.Move(legacy, dir);
                    old.Name = name;
                    old.Save(dir);
                }

                // the newest version of it (name, name-v2, ...): one made again for newer mods goes beside the last
                dir = Latest(dir);
                string label = Path.GetFileName(dir);
                InstanceInfo? info = InstanceInfo.Load(dir);
                string? replaces = null;
                if (info != null && info.Ready)
                {
                    log($"instance {label}: {dir}");
                    info.LastUsed = DateTime.Now;
                    List<string>? newer = set.Count > 0 && _settings.CkanCheckHours >= 0 && _settings.Ckan != null &&
                                          DateTime.Now - info.CkanChecked >= TimeSpan.FromHours(_settings.CkanCheckHours)
                        ? Newer(dir, set, log)
                        : null;
                    if (newer == null || newer.Count == 0)
                    {
                        if (newer != null)
                            info.CkanChecked = DateTime.Now;
                        info.Save(dir);
                        // (KSPBurst's compiler package, unpacked by its first run here: the shared one's)
                        BurstShare.Share(dir, Root, log);
                        EnsureQuickStart(dir, info, log);
                        return new KspInstall(dir);
                    }

                    // made again, as CI makes its instances each run (CKAN resolves the mods afresh: a dependency added
                    // since, as well as a version), in a folder of its own: runs that have this one carry on in it, and it is
                    // pruned once unused (ksptest instances prune)
                    info.Save(dir);
                    replaces = dir;
                    dir = NextVersion(dir);
                    label = Path.GetFileName(dir);
                    log($"instance {label}: newer mods than {Path.GetFileName(replaces)} on CKAN: {string.Join(", ", newer)}");
                }

                if (Directory.Exists(dir))
                {
                    log($"instance {label}: removing an unfinished one");
                    StockBase.DeleteTree(dir);
                }

                log($"instance {label}: making it in {dir}" + (set.Count + local.Count > 0 ? $" with {string.Join(", ", set.Concat(local))}" : " (stock)"));
                var clock = Stopwatch.StartNew();
                try
                {
                    StockBase.Create(source.Root, dir, log);
                    info = new InstanceInfo
                    {
                        Name = label, Mods = set, Local = local, GameSource = source.Root, GameBuild = build, Created = DateTime.Now, LastUsed = DateTime.Now,
                    };
                    info.Save(dir);
                    if (set.Count > 0)
                    {
                        if (_settings.Ckan == null)
                            throw new InvalidOperationException("no CKAN to install the mods with: " + Setup.Hint);
                        var ckan = new Ckan(_settings.Ckan);
                        foreach (string repo in Split(_settings.CkanRepos))
                            ckan.AddRepo(dir, repo, log);
                        ckan.Update(dir, log);
                        ckan.Install(dir, set, log);
                        info.Installed = ckan.Installed(dir);
                        info.CkanChecked = DateTime.Now;
                    }

                    info.Ready = true;
                    info.Save(dir);
                }
                catch (Exception)
                {
                    log($"instance {label}: making it failed; removing {dir}");
                    try { StockBase.DeleteTree(dir); }
                    catch (Exception e) { log($"could not remove {dir}: {e.Message}"); }
                    throw;
                }

                if (replaces != null)
                    CopyKept(replaces, dir, log);
                log($"instance {label}: ready in {clock.Elapsed.TotalSeconds:F0} s" +
                    (info.Installed.Count > 0 ? ": " + string.Join(", ", info.Installed.Select(kv => $"{kv.Key} {kv.Value}")) : ""));
                EnsureQuickStart(dir, info, log);
                return new KspInstall(dir);
            }
        }

        /// <summary>
        ///     The mod every instance gets for playing it by hand: QuickStart, set to go straight into the last save's SPH.
        ///     The runner switches it off for its own runs (<see cref="InstallTweaks.DisableQuickStart" />).  Not part of the
        ///     instance's name, so instances made before it get it on their next use instead of being made again.
        /// </summary>
        public const string QuickStartMod = "QuickStart";

        // QuickStart's settings: gameScene 6 = GameScenes.EDITOR, editorFacility 2 = EditorFacility.SPH
        private static readonly string[] QuickStartConfig =
        {
            "Enabled = True", "Debug = False", "WaitLoading = 0.5", "editorTimeToSave = 30", "enableEditorAutoSaveShip = True",
            "enableEditorLoadAutoSave = True", "enablePauseOnFlight = False", "evenlySpaceToggles = True", "abbreviations = False",
            "enableBlackScreen = True", "enableStopWatch = True", "gameScene = 6", "editorFacility = 2", "Lang = EN", "KeyEscape = Escape",
        };

        /// <summary>
        ///     Installs QuickStart (and what it depends on) into an instance that has none, its scene set to the SPH.  One that
        ///     has it is left as it is (settings changed by hand stay).  A failure is only logged: the instance still runs.
        /// </summary>
        private void EnsureQuickStart(string dir, InstanceInfo info, Action<string> log)
        {
            string qs = Path.Combine(dir, "GameData", "QuickMods", "QuickStart");
            if (Directory.Exists(qs) || _settings.Ckan == null)
                return;
            try
            {
                var ckan = new Ckan(_settings.Ckan);
                try { ckan.Install(dir, new[] { QuickStartMod }, log); }
                catch (Exception)
                {
                    // an instance's module list is as old as the instance: refreshed once
                    ckan.Update(dir, log);
                    ckan.Install(dir, new[] { QuickStartMod }, log);
                }

                info.Installed = ckan.Installed(dir);
                info.Save(dir);
                Directory.CreateDirectory(qs);
                File.WriteAllLines(Path.Combine(qs, "Config.txt"), QuickStartConfig);
                log($"instance {info.Name}: QuickStart installed (opens the last save's SPH; off during runs)");
            }
            catch (Exception e)
            {
                log($"instance {info.Name}: QuickStart not installed: {e.Message}");
            }
        }

        /// <summary>
        ///     The instance's CKAN modules (dependencies and QuickStart too) CKAN has a newer version of, its module list
        ///     updated first, a mod the set pins ("Id=version") aside; null when CKAN cannot say (unreachable, refusing):
        ///     the instance is used as it is.
        /// </summary>
        private List<string>? Newer(string dir, List<string> set, Action<string> log)
        {
            try
            {
                var ckan = new Ckan(_settings.Ckan!);
                ckan.Update(dir, log);
                var pinned = new HashSet<string>(set.Where(m => m.Contains('=')).Select(m => m.Split('=')[0].Trim()), StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> upgradable = ckan.Upgradable(dir).Where(kv => !pinned.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
                if (upgradable.Count == 0)
                    return new List<string>();
                // not the ones CKAN would only install again (a local mod's folder in place of its copy): the same version
                Dictionary<string, string> latest = ckan.Available(dir, upgradable.Keys);
                return upgradable.Where(kv => latest.TryGetValue(kv.Key, out string? v) && v != kv.Value).OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(kv => $"{kv.Key} {kv.Value} -> {latest[kv.Key]}").ToList();
            }
            catch (Exception e) when (e is InvalidOperationException || e is IOException || e is System.ComponentModel.Win32Exception)
            {
                log($"could not check CKAN for newer mods: {e.Message}");
                return null;
            }
        }

        /// <summary>The instance's newest version: the folder itself or name-vN, the highest N made, else the highest begun.</summary>
        private static string Latest(string dir)
        {
            List<(int N, string Dir)> versions = Versions(dir);
            return versions.Where(v => InstanceInfo.Load(v.Dir)?.Ready == true).Select(v => v.Dir).FirstOrDefault()
                   ?? versions.Select(v => v.Dir).FirstOrDefault() ?? dir;
        }

        // name-v(N+1) for name-vN (name counting as 1); one there unfinished is removed and made again
        private static string NextVersion(string current)
        {
            Match m = Regex.Match(current.TrimEnd('\\', '/'), @"^(.*?)(?:-v(\d+))?$");
            return $"{m.Groups[1].Value}-v{(m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 1) + 1}";
        }

        // the instance's folders, newest first: name is 1, name-v2 2, ... (the base given as either)
        private static List<(int N, string Dir)> Versions(string dir)
        {
            string first = Regex.Replace(dir.TrimEnd('\\', '/'), @"-v\d+$", "");
            string parent = Path.GetDirectoryName(first)!, name = Path.GetFileName(first);
            var versions = new List<(int N, string Dir)>();
            if (Directory.Exists(first))
                versions.Add((1, first));
            if (Directory.Exists(parent))
                foreach (string d in Directory.GetDirectories(parent, name + "-v*"))
                    if (Regex.Match(Path.GetFileName(d), "^" + Regex.Escape(name) + @"-v(\d+)$") is Match m && m.Success)
                        versions.Add((int.Parse(m.Groups[1].Value), d));
            return versions.OrderByDescending(v => v.N).ToList();
        }

        /// <summary>What a new version of an instance takes from the one it replaces: saves played in it by hand, its settings.cfg.</summary>
        private static void CopyKept(string from, string to, Action<string> log)
        {
            try
            {
                if (Directory.Exists(Path.Combine(from, "saves")))
                    Deployer.CopyDir(Path.Combine(from, "saves"), Path.Combine(to, "saves"));
                if (File.Exists(Path.Combine(from, "settings.cfg")))
                    File.Copy(Path.Combine(from, "settings.cfg"), Path.Combine(to, "settings.cfg"), true);
            }
            catch (IOException e)
            {
                log($"could not copy the saves and settings.cfg of {from}: {e.Message}");
            }
        }

        /// <summary>The instances in the instances folder, finished or not (not its .shared).</summary>
        public List<InstanceInfo> List() =>
            !Directory.Exists(Root)
                ? new List<InstanceInfo>()
                : Directory.GetDirectories(Root).Where(d => !Path.GetFileName(d).StartsWith("."))
                    .Select(d => InstanceInfo.Load(d) ?? new InstanceInfo { Name = Path.GetFileName(d) })
                    .OrderBy(i => i.Name).ToList();

        /// <summary>
        ///     The instances not used in a number of days (their manifests' last use), and the thin clones of each
        ///     (name@n): what <c>ksptest instances prune</c> lists, and deletes with --delete. Each by its own manifest's
        ///     last use (a clone of an install outside the folder too); one without a manifest only with its instance.
        /// </summary>
        public List<string> Unused(double days)
        {
            DateTime before = DateTime.Now.AddDays(-days);
            List<InstanceInfo> all = List();
            var unused = new HashSet<string>(all.Where(i => i.Ready && i.LastUsed < before).Select(i => i.Name), StringComparer.OrdinalIgnoreCase);
            foreach (InstanceInfo c in all.Where(i => i.Name.Contains('@')))
                if (unused.Contains(c.Name.Substring(0, c.Name.IndexOf('@'))))
                    unused.Add(c.Name);
            return unused.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Deletes an instance (by name): the source's folders it links to stay.</summary>
        public void Delete(string name, Action<string> log)
        {
            string dir = Path.Combine(Root, name);
            if (!Directory.Exists(dir))
                throw new DirectoryNotFoundException($"no instance {name} in {Root}");
            var install = new KspInstall(dir);
            if (install.Running().Count > 0)
                throw new InvalidOperationException($"KSP is running from {dir}");
            using (FileMutex.Acquire(Path.Combine(Root, name + ".lock"), $"another process using instance {name}", TimeSpan.FromMinutes(10), log))
                StockBase.DeleteTree(dir);
            log($"deleted {dir}");
        }

        /// <summary>Trimmed, without duplicates (case ignored), in a stable order.</summary>
        public static List<string> Normalize(IEnumerable<string> mods) =>
            mods.Select(m => m.Trim()).Where(m => m.Length > 0)
                .GroupBy(m => m.ToLowerInvariant()).Select(g => g.First())
                .OrderBy(m => m.ToLowerInvariant(), StringComparer.Ordinal).ToList();

        /// <summary>A local mod is given as the path of its GameData/ModName folder; a CKAN identifier has no slashes.</summary>
        public static bool IsLocal(string mod) => mod.Contains("/") || mod.Contains("\\");

        /// <summary>A local mod's name, as GameData has it: its folder's.</summary>
        public static string LocalName(string path) =>
            RepoMod.Is(path) ? RepoMod.Name(path) : Path.GetFileName(path.Trim().TrimEnd('/', '\\'));

        /// <summary>
        ///     "Id;Id=version, Id" into identifiers; a mod given as a repository at a commit becomes its folder in its
        ///     checkout (<see cref="RepoMod" />), a local mod like a path.
        /// </summary>
        public static IEnumerable<string> Split(string? mods) =>
            (mods ?? "").Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(m => m.Trim()).Where(m => m.Length > 0)
                .Select(m => RepoMod.Is(m) ? RepoMod.Folder(m) : m);

        private static string GameBuild(KspInstall source)
        {
            // Windows' build has buildID64.txt, Linux's buildID.txt
            string? id = new[] { "buildID64.txt", "buildID.txt" }.Select(f => Path.Combine(source.Root, f)).FirstOrDefault(File.Exists);
            return id != null ? File.ReadAllText(id).Trim() : "unknown";
        }

        private static string Name(List<string> set, List<string> local, string build, KspInstall source, bool legacy = false)
        {
            string dlc = string.Join(",", new[] { "SquadExpansion/MakingHistory", "SquadExpansion/Serenity" }
                .Where(d => Directory.Exists(Path.Combine(source.GameData, d))));
            // without local mods the key is what it was before they counted, so those instances keep their names
            string key = build + "\n" + dlc + "\n" + string.Join("\n", set.Select(m => m.ToLowerInvariant())) +
                         string.Concat(local.Select(m => "\nlocal:" + m.ToLowerInvariant()));
            using var sha = SHA256.Create();
            string hash = string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(key)).Take(4).Select(b => b.ToString("x2")));
            // as many whole mod names as fit, then how many more: FerramAerospaceResearchContinued_1more-6e709356. Only
            // letters, digits and _ . -: RP-1 refuses to start in a path with ' + or &
            string slug = set.Count + local.Count == 0 ? "stock" : "";
            List<string> names = set.Concat(local).Select(m => Regex.Replace(m.Split('=')[0], @"[^A-Za-z0-9_.-]", "_")).ToList();
            int shown = 0;
            while (shown < names.Count && (shown == 0 || slug.Length + 1 + names[shown].Length <= 40))
                slug += (shown == 0 ? "" : legacy ? "+" : "_") + names[shown++];
            if (shown < names.Count)
                slug += legacy ? $"+{names.Count - shown}" : $"_{names.Count - shown}more";
            return $"{slug}-{hash}";
        }
    }

    /// <summary>What an instance is (KspTest-instance.json in its root): what it was made for and from, and what CKAN installed.</summary>
    public sealed class InstanceInfo
    {
        public string Name = "";
        public List<string> Mods = new List<string>();
        /// <summary>The local mods it was made for, by folder name: each run copies them in.</summary>
        public List<string> Local = new List<string>();
        public string GameSource = "";
        public string GameBuild = "";
        public DateTime Created;
        public DateTime LastUsed;
        public bool Ready;
        /// <summary>When its mods were last made the newest CKAN has (made, or upgraded on a use).</summary>
        public DateTime CkanChecked;

        /// <summary>Every module CKAN installed, dependencies too, with its version.</summary>
        public Dictionary<string, string> Installed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static InstanceInfo? Load(string dir)
        {
            string file = Path.Combine(dir, InstanceManager.ManifestName);
            if (!File.Exists(file))
                return null;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(file));
                JsonElement r = doc.RootElement;
                var i = new InstanceInfo
                {
                    Name = r.GetProperty("name").GetString() ?? "",
                    GameSource = r.GetProperty("gameSource").GetString() ?? "",
                    GameBuild = r.GetProperty("gameBuild").GetString() ?? "",
                    Created = r.GetProperty("created").GetDateTime(),
                    LastUsed = r.GetProperty("lastUsed").GetDateTime(),
                    Ready = r.GetProperty("ready").GetBoolean(),
                };
                foreach (JsonElement m in r.GetProperty("mods").EnumerateArray())
                    i.Mods.Add(m.GetString()!);
                if (r.TryGetProperty("local", out JsonElement local))
                    foreach (JsonElement m in local.EnumerateArray())
                        i.Local.Add(m.GetString()!);
                if (r.TryGetProperty("ckanChecked", out JsonElement checkedAt))
                    i.CkanChecked = checkedAt.GetDateTime();
                foreach (JsonProperty p in r.GetProperty("installed").EnumerateObject())
                    i.Installed[p.Name] = p.Value.GetString() ?? "";
                return i;
            }
            catch (Exception)
            {
                return null;   // unreadable: an unfinished instance
            }
        }

        public void Save(string dir)
        {
            using var stream = new MemoryStream();
            using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteString("name", Name);
                w.WriteStartArray("mods");
                foreach (string m in Mods)
                    w.WriteStringValue(m);
                w.WriteEndArray();
                w.WriteStartArray("local");
                foreach (string m in Local)
                    w.WriteStringValue(m);
                w.WriteEndArray();
                w.WriteString("gameSource", GameSource);
                w.WriteString("gameBuild", GameBuild);
                w.WriteString("created", Created);
                w.WriteString("lastUsed", LastUsed);
                w.WriteBoolean("ready", Ready);
                if (CkanChecked != default)
                    w.WriteString("ckanChecked", CkanChecked);
                w.WriteStartObject("installed");
                foreach (KeyValuePair<string, string> kv in Installed.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                    w.WriteString(kv.Key, kv.Value);
                w.WriteEndObject();
                w.WriteEndObject();
            }

            File.WriteAllBytes(Path.Combine(dir, InstanceManager.ManifestName), stream.ToArray());
        }
    }
}
