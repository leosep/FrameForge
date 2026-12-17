using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace FrameForge;

public record Saved(bool Existed, int Kind, string? Value);
public record CmdResult(int ExitCode, string Output);

public static class Engine
{
    static readonly string DefaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FrameForge");
    // Only the test project changes this. Never read it from the environment: the app runs
    // elevated and an unprivileged user controls the environment it inherits.
    internal static string Dir = DefaultDir;
    static string File_ => Path.Combine(Dir, "backup.json");
    static string CmdFile_ => Path.Combine(Dir, "cmdbackup.json");
    static string LogDir => Path.Combine(Dir, "logs");
    // Concurrent: the UI reads them (HasBackup) while a background operation writes.
    static ConcurrentDictionary<string, Saved> backup = new(StringComparer.OrdinalIgnoreCase);
    // ORIGINAL-value backups for commands (powercfg, fsutil, hibernation,
    // active plan, services, Nagle) + “Applied::name” marker. Key => value.
    static ConcurrentDictionary<string, string> cmdBackup = new(StringComparer.OrdinalIgnoreCase);
    // One apply/revert/self-test at a time. The UI thread must never take it (log callbacks wait for the UI).
    static readonly object OpLock = new();

    static readonly Regex GuidRe = new(@"([0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12})", RegexOptions.Compiled);
    static readonly Regex HexRe = new(@"0[xX]([0-9a-fA-F]+)", RegexOptions.Compiled);
    // {orig:Key:default} in RevertCmds: replaced with the saved original value,
    // or with the typical “default” value if there is no backup (1st version, etc.).
    // Letters, digits and dashes only: nothing cmd.exe could interpret (&, |, >, ", etc.).
    static readonly Regex SafeTokenRe = new(@"^[A-Za-z0-9\-]{1,64}$", RegexOptions.Compiled);
    static readonly Regex OrigRe = new(@"\{orig:([^}:]+):([^}]*)\}", RegexOptions.Compiled);
    static string MarkKey(Tweak t) => "Applied::" + t.Name;
    // Written BEFORE the first change, so an apply that failed or was cut halfway can still be reverted.
    static string TouchKey(Tweak t) => "Touched::" + t.Name;

    static bool _secured;
    // Backups are read and restored as Administrator: if an unprivileged user
    // could edit them, they could make FrameForge write arbitrary values.
    // The folder is left to SYSTEM and Administrators only (SIDs, valid in any language).
    static void SecureDir()
    {
        if (Dir != DefaultDir) return;
        // Any user can create folders in ProgramData: a planted junction would redirect our writes.
        var di = new DirectoryInfo(Dir);
        if (di.Exists && (di.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            LoadError = $"'{Dir}' is a link to another folder. Delete it and reopen FrameForge.";
            return;
        }
        if (_secured) return; _secured = true;
        try
        {
            Directory.CreateDirectory(Dir);
            Run($"icacls \"{Dir}\" /setowner *S-1-5-32-544 /T /C /Q");
            // /reset first: /grant:r alone would keep explicit permissions other accounts already had.
            Run($"icacls \"{Dir}\" /reset /C /Q");
            var r = Run($"icacls \"{Dir}\" /inheritance:r /grant:r \"*S-1-5-18:(OI)(CI)F\" \"*S-1-5-32-544:(OI)(CI)F\" /C /Q");
            if (r.ExitCode != 0) Warnings.Add("Could not restrict access to the backup folder: " + r.Output);
            Run($"icacls \"{Dir}\\*\" /reset /T /C /Q");
        }
        catch (Exception ex) { Warnings.Add("Could not restrict access to the backup folder: " + ex.Message); }
    }

    // Problems found by Load(), for the UI to show.
    public static readonly List<string> Warnings = new();
    // Backups exist but could not be read (locked, no access): changing anything would overwrite them.
    public static string? LoadError { get; private set; }

    public static void Load()
    {
        Warnings.Clear(); LoadError = null;
        SecureDir();
        if (LoadError != null) return;
        backup = LoadDict<Saved>(File_);
        cmdBackup = LoadDict<string>(CmdFile_);
    }

    static ConcurrentDictionary<string, T> LoadDict<T>(string path) where T : class
    {
        var result = new ConcurrentDictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        // The .bak is the previous generation, kept by WriteAtomic.
        foreach (var p in new[] { path, path + ".bak" })
        {
            try
            {
                if (!File.Exists(p)) continue;
                var d = JsonSerializer.Deserialize<Dictionary<string, T?>>(File.ReadAllText(p)) ?? throw new JsonException("empty document");
                foreach (var (k, v) in d) if (v != null) result[k] = v;
                if (p != path) Warnings.Add($"{Path.GetFileName(path)} was missing or damaged: recovered from its previous copy.");
                return result;
            }
            catch (JsonException)
            {
                // Never overwrite a damaged backup: it may still be repairable by hand.
                string aside = $"{p}.corrupt-{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Move(p, aside, true); Warnings.Add($"{Path.GetFileName(p)} is damaged; kept as {Path.GetFileName(aside)}."); }
                catch (Exception ex) { LoadError = $"'{p}' is damaged and could not be set aside: {ex.Message}"; return result; }
            }
            catch (Exception ex) { LoadError = $"Could not read '{p}': {ex.Message}"; return result; }
        }
        return result;
    }

    static readonly object SaveLock = new();
    static void Save()
    {
        if (LoadError != null) throw new InvalidOperationException("Backups are not available, so nothing was changed. " + LoadError);
        lock (SaveLock)
        {
            Directory.CreateDirectory(Dir);
            WriteAtomic(File_, JsonSerializer.Serialize(new Dictionary<string, Saved>(backup)));
            WriteAtomic(CmdFile_, JsonSerializer.Serialize(new Dictionary<string, string>(cmdBackup)));
        }
    }

    // Temp file + flush + swap: a crash or power cut leaves the old or the new file, never half of one.
    static void WriteAtomic(string path, string text)
    {
        string tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(Encoding.UTF8.GetBytes(text));
            fs.Flush(true);
        }
        for (int i = 0; ; i++)
        {
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, path + ".bak", true); else File.Move(tmp, path);
                return;
            }
            catch (Exception ex) when (i < 4 && (ex is IOException || ex is UnauthorizedAccessException)) { Thread.Sleep(100); } // antivirus/indexer holding it
        }
    }

    // HKCU backups belong to one user: without the SID, a second user of the same PC
    // would get the first one's values back.
    static string LegacyId(RegOp r) => r.Path + "|" + r.Name;
    static string Id(RegOp r) => r.Path.StartsWith(@"HKCU\", StringComparison.Ordinal)
        ? $"HKCU[{UserSid()}]{r.Path[4..]}|{r.Name}" : LegacyId(r);
    // Key under which this value is backed up (versions up to 1.0.2 did not store the SID), or null.
    static string? FindBackup(RegOp r)
    {
        string id = Id(r);
        if (backup.ContainsKey(id)) return id;
        id = LegacyId(r);
        return backup.ContainsKey(id) ? id : null;
    }

    static bool IsMarked(Tweak t) => cmdBackup.ContainsKey(MarkKey(t)) || cmdBackup.ContainsKey(TouchKey(t));
    public static bool HasBackup(Tweak t) => IsMarked(t) || t.Reg.Any(r => FindBackup(r) != null);

    // Games optimized from the Games tab for this user: they are not in the catalog, “Revert all” needs them.
    public static List<Tweak> OptimizedGames()
    {
        var list = new List<Tweak>();
        foreach (var prefix in new[] { $"HKCU[{UserSid()}]{LayersKey[4..]}|", LayersKey + "|" })
            foreach (var key in backup.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                string exe = key[prefix.Length..];
                if (!list.Any(g => g.Name.Equals(exe, StringComparison.OrdinalIgnoreCase))) list.Add(GameTweak(exe));
            }
        return list;
    }

    // ── File logging (%ProgramData%\FrameForge\logs). Must never break a tweak.
    static readonly object LogLock = new();
    static DateTime _pruned;
    public static void AppendFileLog(string s)
    {
        try
        {
            lock (LogLock)
            {
                Directory.CreateDirectory(LogDir);
                if (_pruned != DateTime.Today) try { _pruned = DateTime.Today; foreach (var f in Directory.GetFiles(LogDir, "frameforge-*.log")) { try { if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-14)) File.Delete(f); } catch { } } } catch { }
                File.AppendAllText(Path.Combine(LogDir, $"frameforge-{DateTime.Now:yyyyMMdd}.log"),
                    $"[{DateTime.Now:HH:mm:ss}] {s}{Environment.NewLine}", new UTF8Encoding(true)); // with BOM: Notepad/PS read it correctly
            }
        }
        catch { }
    }

    // ── Real interactive user (elevated-HKCU problem) ──
    static string? _interactiveSid; static bool _sidResolved;
    static string UserSid()
    {
        if (InteractiveSid() is { } sid) return sid;
        using var me = WindowsIdentity.GetCurrent();
        return me.User?.Value ?? "";
    }
    static readonly object SidLock = new();
    static string? InteractiveSid()
    {
        lock (SidLock)
        {
            if (!_sidResolved) { ResolveInteractiveSid(); _sidResolved = true; }
            return _interactiveSid;
        }
    }
    static void ResolveInteractiveSid()
    {
        try
        {
            string? current = WindowsIdentity.GetCurrent().User?.Value;
            // explorer.exe always runs as the interactive (non-elevated) user:
            // its SID identifies the real profile HKCU tweaks belong to.
            // (Verified via WMI: Win32_Process.GetOwnerSid returns the “S-1-5-21-…” SID.)
            // Only OUR session: with fast user switching, another user's explorer.exe is running too.
            using var me = Process.GetCurrentProcess();
            using var s = new ManagementObjectSearcher($"SELECT Handle FROM Win32_Process WHERE Name='explorer.exe' AND SessionId={me.SessionId}");
            s.Options.Timeout = TimeSpan.FromSeconds(15);
            foreach (ManagementObject o in s.Get())
            {
                using (o)
                {
                    string? sid = o.InvokeMethod("GetOwnerSid", null, null)?["Sid"]?.ToString();
                    if (sid == current) { _interactiveSid = null; break; }
                    if (!string.IsNullOrEmpty(sid)) _interactiveSid = sid;
                }
            }
        }
        catch (Exception ex) { _interactiveSid = null; AppendFileLog("WARNING: could not identify the interactive user: " + ex.Message); }
    }

    public static string HkcuTargetNote()
    {
        var sid = InteractiveSid();
        return sid == null ? ""
            : $"Note: the process is elevated under a different account. HKCU tweaks will be written to the interactive user's profile (SID {sid}), not the administrator's.";
    }

    static (RegistryKey root, string sub) Resolve(string p)
    {
        int i = p.IndexOf('\\');
        if (i < 0) throw new ArgumentException($"Invalid registry path: '{p}'.");
        var hive = p[..i]; var rest = p[(i + 1)..];
        if (hive == "HKLM") return (Registry.LocalMachine, rest);
        if (hive == "HKU") return (Registry.Users, rest);
        if (hive != "HKCU") throw new ArgumentException($"Unknown hive in '{p}' (use HKLM/HKCU/HKU).");
        var sid = InteractiveSid();
        // If we elevated with another account, the admin's HKCU is NOT the user's: redirect to HKU\<SID>.
        return sid == null ? (Registry.CurrentUser, rest) : (Registry.Users, sid + "\\" + rest);
    }

    // IFEO is read per view (32/64-bit) depending on the game: mirrored to Registry32
    // so 32-bit games see it too. Best-effort (the important part
    // is already in the 64-bit view).
    static void IfeoMirror(string path, string name, object? value, RegistryValueKind kind, Saved? revertTo)
    {
        if (!path.Contains("Image File Execution Options", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            string sub = path[(path.IndexOf('\\') + 1)..];
            using var b = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            if (revertTo == null && value != null) { using var k = b.CreateSubKey(sub); k?.SetValue(name, value, kind); }
            else
            {
                using var k = b.OpenSubKey(sub, true);
                if (k != null)
                {
                    if (revertTo == null || !revertTo.Existed) k.DeleteValue(name, false);
                    else k.SetValue(name, RestoreValue(revertTo, path + "|" + name), (RegistryValueKind)revertTo.Kind);
                }
            }
        }
        catch { }
    }

    static int ParseDword(string? v, string id)
    {
        // Tolerant: “-1” (int ToString) and “4294967295” (uint) are the same in a DWORD.
        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return i;
        if (uint.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u)) return unchecked((int)u);
        throw new InvalidOperationException($"Unreadable backup ({id}): '{v}'.");
    }
    static long ParseQword(string? v, string id)
    {
        if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) return l;
        if (ulong.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u)) return unchecked((long)u);
        throw new InvalidOperationException($"Unreadable backup ({id}): '{v}'.");
    }
    static object RestoreValue(Saved s, string id) => (RegistryValueKind)s.Kind switch
    {
        RegistryValueKind.DWord => ParseDword(s.Value, id),
        RegistryValueKind.QWord => ParseQword(s.Value, id),
        RegistryValueKind.Binary or RegistryValueKind.None => Convert.FromBase64String(s.Value ?? ""),
        RegistryValueKind.MultiString => JsonSerializer.Deserialize<string[]>(s.Value ?? "[]") ?? Array.Empty<string>(),
        _ => (object)(s.Value ?? ""),
    };

    static Saved Capture(RegistryKey? k, string name)
    {
        var cur = k?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (k == null || cur == null) return new(false, 0, null);
        var kind = k.GetValueKind(name);
        if (kind == RegistryValueKind.Unknown) throw new InvalidOperationException("its current value has an unsupported type and could not be backed up.");
        return new(true, (int)kind, cur switch
        {
            byte[] b => Convert.ToBase64String(b),
            string[] a => JsonSerializer.Serialize(a),
            _ => Convert.ToString(cur, CultureInfo.InvariantCulture),
        });
    }

    // Some values pack several settings in one string: add ours and keep the rest.
    static string[] Parts(object? v, char sep) => (v as string ?? "").Split(sep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    internal static object Merged(RegOp r, object? cur)
    {
        if (r.Merge == Merge.Pairs) // “Name=1;Other=2;”
        {
            static string Key(string p) => p.Split('=')[0].Trim();
            var ours = Parts(r.Value, ';');
            var kept = Parts(cur, ';').Where(p => !ours.Any(o => Key(o).Equals(Key(p), StringComparison.OrdinalIgnoreCase)));
            return string.Concat(kept.Concat(ours).Select(p => p + ";"));
        }
        if (r.Merge == Merge.Flags) // “~ FLAG1 FLAG2”
        {
            var have = Parts(cur, ' ').ToList();
            if (have.Count == 0) return r.Value;
            if (have[0] is not ("~" or "#" or "$")) have.Insert(0, "~");
            have.AddRange(Parts(r.Value, ' ').Where(f => f != "~" && !have.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList());
            return string.Join(' ', have);
        }
        return r.Value;
    }

    // ── Apply / Revert ──
    static string Short(string c) => c.Length > 90 ? c[..90] + "…" : c;

    // Logging must never interrupt an operation halfway (e.g. the window is gone).
    static Action<string> SafeLog(Action<string> log) => m => { try { log(m); } catch { } };

    static void RunLogged(string c, bool tolerant, Action<string> L, List<string> errors)
    {
        L("   > " + Short(c, 220));
        try
        {
            var r = Run(c);
            if (!string.IsNullOrWhiteSpace(r.Output)) L("     " + Short(r.Output, 4000).Replace("\n", "\n     "));
            if (r.ExitCode != 0 && !tolerant) errors.Add($"Command '{Short(c)}' failed (exit code {r.ExitCode}).");
            else L(r.ExitCode == 0 ? "     (exit code: 0)" : "     (tolerated warning, code " + r.ExitCode + ")");
        }
        catch (Exception ex)
        {
            if (tolerant) L("     (tolerated warning: " + ex.Message + ")");
            else errors.Add($"Command '{Short(c)}' could not run: {ex.Message}");
        }
    }

    public static void Apply(Tweak t, Action<string> log) { lock (OpLock) ApplyCore(t, SafeLog(log)); }
    static void ApplyCore(Tweak t, Action<string> L)
    {
        var errors = new List<string>();
        bool mouseTouched = false;

        // 1) Back everything up and get it on disk BEFORE changing anything.
        //    If it can't be saved, Save throws and the PC stays untouched.
        var writable = new List<RegOp>();
        foreach (var r in t.Reg)
        {
            try
            {
                if (FindBackup(r) == null)
                {
                    var (root, sub) = Resolve(r.Path);
                    using var k = root.OpenSubKey(sub, false);
                    backup[Id(r)] = Capture(k, r.Name);
                }
                writable.Add(r);
            }
            catch (Exception ex) { errors.Add($"{r.Path} » {r.Name}: {ex.Message}"); }
        }
        // Only the first time: on a reapply the current state is ours, not the original.
        if (!IsMarked(t)) BackupCommandState(t, L);
        cmdBackup[TouchKey(t)] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        Save();

        // 2) Change.
        foreach (var r in writable)
        {
            try
            {
                var (root, sub) = Resolve(r.Path);
                using var k = root.CreateSubKey(sub, true) ?? throw new InvalidOperationException("could not create/open the key.");
                k.SetValue(r.Name, Merged(r, r.Merge == Merge.None ? null : k.GetValue(r.Name)), r.Kind);
                IfeoMirror(r.Path, r.Name, r.Value, r.Kind, null);
                if (r.Path.Contains(@"Control Panel\Mouse", StringComparison.OrdinalIgnoreCase)) mouseTouched = true;
            }
            catch (Exception ex) { errors.Add($"{r.Path} » {r.Name}: {ex.Message}"); }
        }
        foreach (var raw in t.ApplyCmds)
        {
            bool tolerant = raw.StartsWith('~'); // “~cmd”: benign failure (e.g. sc stop on an already stopped service)
            string c = tolerant ? raw[1..] : raw;
            if (!c.Contains("duplicatescheme")) { RunLogged(c, tolerant, L, errors); continue; }

            // Duplicating the Ultimate plan creates a new GUID each time: reuse ours if it is still there.
            if (UltimateActive()) { L("   (already on the Ultimate plan: no extra duplicate created)"); continue; }
            var before = SchemeGuids();
            if (cmdBackup.TryGetValue("UltimateCreated", out var mine) && before.Contains(mine) && Guid.TryParse(mine, out var mg))
            { RunLogged($"powercfg /setactive {mg:D}", tolerant, L, errors); continue; }
            RunLogged(c, tolerant, L, errors);
            CaptureCreatedScheme(before, L);
        }
        try { RefreshSystem(mouseTouched, L); } catch (Exception ex) { L("   (warning: system refresh: " + ex.Message + ")"); }
        // Only marked as applied if EVERYTHING went well (exit codes included).
        if (errors.Count > 0) throw new InvalidOperationException("Not fully applied:\n - " + string.Join("\n - ", errors));
        cmdBackup[MarkKey(t)] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        Save();
        // Real check: a command finishing without error doesn't guarantee the change stuck.
        if (!IsApplied(t))
            throw new InvalidOperationException("Commands finished without error, but the follow-up check shows the change did NOT stick (it may need a restart or may not be supported on this PC).");
    }

    public static void Revert(Tweak t, Action<string> log) { lock (OpLock) RevertCore(t, SafeLog(log)); }
    static void RevertCore(Tweak t, Action<string> L)
    {
        if (LoadError != null) Save(); // throws with the reason
        var errors = new List<string>();
        foreach (var r in t.Reg)
        {
            try
            {
                string? id = FindBackup(r);
                if (id == null) { L($"   (no backup of {r.Name}: skipped)"); continue; }
                var s = backup[id];
                var (root, sub) = Resolve(r.Path);
                bool prune = false;
                // Only recreate the key if there is a value to put back: don't leave empty keys behind.
                using (var k = s.Existed ? root.CreateSubKey(sub, true) : root.OpenSubKey(sub, true))
                {
                    if (k != null)
                    {
                        if (!s.Existed) k.DeleteValue(r.Name, false);
                        else k.SetValue(r.Name, RestoreValue(s, id), (RegistryValueKind)s.Kind);
                        prune = !s.Existed && IsIfeo(r.Path) && k.ValueCount == 0 && k.SubKeyCount == 0;
                    }
                }
                IfeoMirror(r.Path, r.Name, null, r.Kind, s);
                if (prune) PruneIfeo(root, sub); // don't leave empty PerfOptions / exe keys behind
                backup.TryRemove(id, out _);
            }
            catch (Exception ex) { errors.Add($"{r.Path} » {r.Name}: {ex.Message}"); }
        }
        Save();
        var used = new List<string>();
        foreach (var raw in t.RevertCmds)
        {
            bool tolerant = raw.StartsWith('~');
            string? c = PrepareRevert(SubstituteOrig(tolerant ? raw[1..] : raw, used), used, L);
            if (c != null) RunLogged(c, tolerant, L, errors);
        }
        RestoreCommandState(t, L, used, errors);
        try { RefreshSystem(t.Reg.Any(r => r.Path.Contains(@"Control Panel\Mouse", StringComparison.OrdinalIgnoreCase)), L); } catch { }
        // Originals are dropped only once everything is back: after a failure, reverting again must still have them.
        if (errors.Count > 0) throw new InvalidOperationException("Not fully reverted (you can try again):\n - " + string.Join("\n - ", errors));
        foreach (var k in used) cmdBackup.TryRemove(k, out _);
        cmdBackup.TryRemove(MarkKey(t), out _);
        cmdBackup.TryRemove(TouchKey(t), out _);
        Save();
    }

    // Adapts an undo command to the current system; null = there is nothing to undo.
    static string? PrepareRevert(string c, List<string> used, Action<string> L)
    {
        if (c.StartsWith("bcdedit /deletevalue disabledynamictick", StringComparison.OrdinalIgnoreCase))
        {
            if (cmdBackup.TryGetValue("BcdDynamicTick", out var old) && old is "yes" or "no")
            { used.Add("BcdDynamicTick"); return "bcdedit /set disabledynamictick " + old; }
            var (read, value) = BcdDynamicTick();
            if (read && value == null) { L("   (disabledynamictick is already unset)"); return null; } // deletevalue would fail
        }
        if (c.StartsWith("powercfg /setacvalueindex", StringComparison.OrdinalIgnoreCase) && GuidRe.Match(c) is { Success: true } g)
        {
            var plans = SchemeGuids();
            if (plans.Count > 0 && !plans.Contains(g.Value)) { L("   (the power plan that was changed no longer exists: nothing to restore)"); return null; }
        }
        return c;
    }

    static bool IsIfeo(string p) => p.Contains("Image File Execution Options", StringComparison.OrdinalIgnoreCase);
    static void PruneIfeo(RegistryKey root, string sub)
    {
        try
        {
            root.DeleteSubKey(sub, false);
            int i = sub.LastIndexOf('\\');
            if (i < 0) return;
            string parent = sub[..i];
            if (parent.EndsWith("Image File Execution Options", StringComparison.OrdinalIgnoreCase)) return;
            bool empty;
            using (var pk = root.OpenSubKey(parent)) empty = pk != null && pk.ValueCount == 0 && pk.SubKeyCount == 0;
            if (empty) root.DeleteSubKey(parent, false);
        }
        catch { } // best-effort cleanup
    }

    static string Short(string c, int n) => c.Length > n ? c[..n] + "…" : c;

    // ── Prior-state backup for COMMANDS (not just registry) ──
    static void BackupCommandState(Tweak t, Action<string> L)
    {
        void Keep(string key, string? value)
        {
            if (value == null) L($"   (warning: original value of {key} not readable; reverting will use the Windows default)");
            else cmdBackup.TryAdd(key, value); // never replace an ORIGINAL already saved
        }
        // The value belongs to ONE plan: the active plan may be another one by the time it is reverted.
        void KeepPower(string key, string sub, string setting)
        {
            string plan = ActiveScheme().Guid;
            var v = ReadPowerAcIndex(sub, setting);
            Keep(key, v?.ToString(CultureInfo.InvariantCulture));
            Keep(key + "Plan", plan);
        }
        foreach (var raw in t.ApplyCmds)
        {
            string c = raw.StartsWith("~") ? raw[1..] : raw;
            try
            {
                if (c.Contains("PROCTHROTTLEMIN")) KeepPower("ProcThrottleMin", "SUB_PROCESSOR", "PROCTHROTTLEMIN");
                else if (c.Contains("SUB_PCIEXPRESS") && c.Contains("ASPM")) KeepPower("Aspm", "SUB_PCIEXPRESS", "ASPM");
                else if (c.StartsWith("bcdedit /set disabledynamictick", StringComparison.OrdinalIgnoreCase)) { if (BcdDynamicTick().Value is { } v) Keep("BcdDynamicTick", v); }
                else if (c.StartsWith("ps:", StringComparison.OrdinalIgnoreCase) && c.Contains("duplicatescheme")) Keep("PowerScheme", ActiveScheme().Guid);
                else if (c.Contains("TcpAckFrequency")) BackupNagle();
                else if (c.Contains("DisableDeleteNotify", StringComparison.OrdinalIgnoreCase) && c.Contains("set", StringComparison.OrdinalIgnoreCase)) Keep("DisableDeleteNotify", QueryFsutilDigit("DisableDeleteNotify"));
                else if (c.Contains("disablelastaccess", StringComparison.OrdinalIgnoreCase) && c.Contains("set", StringComparison.OrdinalIgnoreCase)) Keep("DisableLastAccess", QueryFsutilDigit("disablelastaccess"));
                else if (c.Trim().Equals("powercfg -h off", StringComparison.OrdinalIgnoreCase)) Keep("Hibernate", HibernateOn() ? "on" : "off");
                else if (c.StartsWith("sc config", StringComparison.OrdinalIgnoreCase))
                {
                    var m = Regex.Match(c, @"sc config\s+(\S+)", RegexOptions.IgnoreCase);
                    if (m.Success) Keep("Svc_" + m.Groups[1].Value, ServiceStartToken(m.Groups[1].Value));
                }
            }
            catch (Exception ex) { L($"   (warning: could not read the original value of '{Short(c)}': {ex.Message})"); }
        }
    }

    internal static string SubstituteOrig(string cmd, List<string> used)
    {
        return OrigRe.Replace(cmd, m =>
        {
            string key = m.Groups[1].Value, def = m.Groups[2].Value;
            if (cmdBackup.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v))
            {
                used.Add(key);
                if (SafeTokenRe.IsMatch(v)) return v;
                AppendFileLog($"WARNING: saved value '{key}' contains disallowed characters; using the typical value '{def}'.");
            }
            return def; // no backup: typical value documented in the catalog
        });
    }

    static void RestoreCommandState(Tweak t, Action<string> L, List<string> used, List<string> errors)
    {
        if (t.RevertCmds.Any(c => c.Contains("TcpAckFrequency"))) RestoreNagle(used, errors);
        if (t.RevertCmds.Any(c => c.Contains("-setactive", StringComparison.OrdinalIgnoreCase))
            && cmdBackup.TryGetValue("UltimateCreated", out var g) && Guid.TryParse(g, out var plan))
        {
            try
            {
                var plans = SchemeGuids();
                if (plans.Count > 0 && !plans.Contains(g)) { used.Add("UltimateCreated"); return; } // deleted by hand
                if (!string.Equals(ActiveScheme().Guid, g, StringComparison.OrdinalIgnoreCase))
                {
                    var r = Run($"powercfg /delete {plan:D}");
                    if (r.ExitCode == 0) { L("   (Ultimate plan duplicated by FrameForge removed)"); used.Add("UltimateCreated"); }
                    else L($"   (warning: could not delete the duplicated plan: {r.Output})");
                }
                else L("   (the Ultimate plan is still active; its duplicate is kept)");
            }
            catch (Exception ex) { L($"   (warning: Ultimate plan cleanup: {ex.Message})"); }
        }
    }

    static void CaptureCreatedScheme(HashSet<string> before, Action<string> L)
    {
        // powercfg -duplicatescheme creates a new GUID each time: saved so it can be deleted on revert.
        try
        {
            var after = SchemeGuids();
            after.ExceptWith(before);
            // Without a “before” list, a lone plan could be the user's own, and revert would delete it.
            if (before.Count > 0 && after.Count == 1) { cmdBackup["UltimateCreated"] = after.First(); Save(); }
            else L("   (warning: duplicated-plan GUID not identified; it won't be deleted on revert)");
        }
        catch (Exception ex) { L("   (warning: duplicated-plan GUID: " + ex.Message + ")"); }
    }

    // ── Real-state reads (“applied” detection) ──
    static int? ReadPowerAcIndex(string subAlias, string settingAlias)
    {
        // powercfg /query localizes labels per language, but the 0x… hex values don't:
        // “Current AC” is always second-to-last and “Current DC” last (verified:
        // ASPM's “Possible Setting Index: 000” lines carry no 0x prefix).
        try
        {
            var r = Run($"powercfg /query SCHEME_CURRENT {subAlias} {settingAlias}");
            if (r.ExitCode != 0) return null;
            var m = HexRe.Matches(r.Output);
            if (m.Count < 2) return null;
            return Convert.ToInt32(m[m.Count - 2].Groups[1].Value, 16);
        }
        catch { return null; }
    }

    static (string Guid, string Name) ActiveScheme()
    {
        var r = Run("powercfg /getactivescheme");
        if (r.ExitCode != 0) throw new InvalidOperationException("powercfg /getactivescheme failed: " + r.Output);
        return ParseActiveScheme(r.Output);
    }
    // “Power Scheme GUID: 8c5e7fda-…  (High performance)”. There is no ‘*’ here: only /list marks the active plan with it.
    internal static (string Guid, string Name) ParseActiveScheme(string output)
    {
        var g = GuidRe.Match(output);
        if (!g.Success) throw new InvalidOperationException("Could not determine the active power plan.");
        string rest = output[(g.Index + g.Length)..].Split('\n')[0];
        int a = rest.IndexOf('('), b = rest.LastIndexOf(')');
        return (g.Value, a >= 0 && b > a ? rest[(a + 1)..b] : "");
    }

    static HashSet<string> SchemeGuids()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try { foreach (Match m in GuidRe.Matches(Run("powercfg /list").Output)) set.Add(m.Groups[1].Value); } catch { }
        return set;
    }

    static bool UltimateActive()
    {
        if (cmdBackup.TryGetValue("UltimateCreated", out var g) && !string.IsNullOrEmpty(g))
        { try { if (string.Equals(ActiveScheme().Guid, g, StringComparison.OrdinalIgnoreCase)) return true; } catch { } }
        try
        {
            string name = ActiveScheme().Name;
            return name.Contains("Ultimate", StringComparison.OrdinalIgnoreCase)
                || name.Contains("ximo", StringComparison.OrdinalIgnoreCase); // “Máximo rendimiento” on Spanish Windows
        }
        catch { return false; }
    }

    // “start=” token for sc.exe. Read from the registry: sc.exe localizes its labels, and WMI
    // can't tell automatic from delayed automatic.
    internal static string? ServiceStartToken(string name)
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
        return k?.GetValue("Start") switch
        {
            2 => k.GetValue("DelayedAutostart") is 1 ? "delayed-auto" : "auto",
            3 => "demand",
            4 => "disabled",
            _ => null,
        };
    }

    static string? QueryFsutilDigit(string what)
    {
        // “DisableLastAccess = 2 (…)”: the number after ‘=’ is never localized. For
        // DisableDeleteNotify the 1st line is NTFS (then ReFS).
        try
        {
            var r = Run($"fsutil behavior query {what}");
            if (r.ExitCode != 0) return null;
            var m = Regex.Match(r.Output, @"=\s*(\d+)");
            return m.Success ? m.Groups[1].Value : null;
        }
        catch { return null; }
    }

    static bool HibernateOn()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Power");
            var v = k?.GetValue("HibernateEnabled");
            if (v != null) return Convert.ToInt64(v, CultureInfo.InvariantCulture) != 0;
        }
        catch { }
        // On recent Windows 10/11 the key may not exist: hiberfil.sys is the available indicator.
        try { return File.Exists(Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "hiberfil.sys")); } catch { return true; }
    }

    const string NagleBase = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces";
    static void BackupNagle()
    {
        // The Nagle script overwrites per-adapter values: previous ones are saved
        // to restore them exactly (Undo alone would only delete them).
        using var b = Registry.LocalMachine.OpenSubKey(NagleBase);
        if (b == null) return;
        foreach (var iface in b.GetSubKeyNames())
        {
            using var k = b.OpenSubKey(iface);
            if (k == null) continue;
            foreach (var vn in new[] { "TcpAckFrequency", "TCPNoDelay" })
            {
                var cur = k.GetValue(vn);
                if (cur != null && !cmdBackup.ContainsKey($"Nagle_{iface}_{vn}"))
                    cmdBackup[$"Nagle_{iface}_{vn}"] = Convert.ToString(cur, CultureInfo.InvariantCulture) ?? "";
            }
        }
    }
    static void RestoreNagle(List<string> used, List<string> errors)
    {
        var keys = cmdBackup.Keys.Where(k => k.StartsWith("Nagle_", StringComparison.Ordinal)).ToList();
        if (keys.Count == 0) return; // there were no previous values: Undo already deleted them, correct
        foreach (var key in keys)
        {
            try
            {
                // Key = Nagle_<interface-GUID>_<value>; the GUID has no ‘_’, so the last ‘_’ splits.
                string rest = key[6..];
                int last = rest.LastIndexOf('_');
                string iface = rest[..last], vn = rest[(last + 1)..];
                using var k = Registry.LocalMachine.OpenSubKey(NagleBase + "\\" + iface, true); // null: adapter removed since
                k?.SetValue(vn, ParseDword(cmdBackup[key], key), RegistryValueKind.DWord);
                used.Add(key);
            }
            catch (Exception ex) { errors.Add($"Could not restore {key}: {ex.Message}"); }
        }
    }
    static bool NagleApplied()
    {
        try
        {
            using var b = Registry.LocalMachine.OpenSubKey(NagleBase);
            if (b == null) return false;
            var ifaces = b.GetSubKeyNames();
            if (ifaces.Length == 0) return false;
            foreach (var iface in ifaces)
            {
                using var k = b.OpenSubKey(iface);
                if (k == null) continue;
                if (Convert.ToString(k.GetValue("TcpAckFrequency"), CultureInfo.InvariantCulture) != "1") return false;
                if (Convert.ToString(k.GetValue("TCPNoDelay"), CultureInfo.InvariantCulture) != "1") return false;
            }
            return true;
        }
        catch { return false; }
    }

    // Read = false: bcdedit failed (no rights…), so a null Value doesn't mean “not set”.
    static (bool Read, string? Value) BcdDynamicTick()
    {
        try { var r = Run("bcdedit /enum {current}"); return r.ExitCode == 0 ? (true, ParseBcdFlag(r.Output, "disabledynamictick")) : (false, null); }
        catch { return (false, null); }
    }
    // Element names are never localized, but their value is (Yes/Sí/Ja/Oui vs No/Nein/Non).
    internal static string? ParseBcdFlag(string output, string name)
    {
        var m = Regex.Match(output, @"^\s*" + Regex.Escape(name) + @"\s+(\S+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        return !m.Success ? null : m.Groups[1].Value.StartsWith("n", StringComparison.OrdinalIgnoreCase) ? "no" : "yes";
    }

    static bool NumEquals(object? cur, object? exp)
    {
        try
        {
            static decimal D(object? o) => o switch
            {
                int i => i, uint u => u, long l => l, ulong u => u,
                short s => s, ushort u => u, byte b => b, sbyte s => s,
                string str when long.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) => p,
                string str when uint.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) => p,
                _ => Convert.ToDecimal(o, CultureInfo.InvariantCulture),
            };
            return D(cur) == D(exp);
        }
        catch { return false; }
    }

    static bool RegMatches(RegOp r)
    {
        try
        {
            var (root, sub) = Resolve(r.Path);
            using var k = root.OpenSubKey(sub, false);
            if (k == null) return false;
            var cur = k.GetValue(r.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (cur == null) return false;
            if (r.Merge != Merge.None)
            {
                char sep = r.Merge == Merge.Pairs ? ';' : ' ';
                var have = Parts(cur, sep);
                return Parts(r.Value, sep).All(p => have.Contains(p, StringComparer.OrdinalIgnoreCase));
            }
            if (r.Kind == RegistryValueKind.Binary) return cur is byte[] cb && r.Value is byte[] eb && cb.SequenceEqual(eb);
            return r.Kind is RegistryValueKind.DWord or RegistryValueKind.QWord
                ? NumEquals(cur, r.Value)
                : string.Equals(Convert.ToString(cur, CultureInfo.InvariantCulture), Convert.ToString(r.Value, CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }
        catch { return false; }
    }

    // null = not verifiable live (ignored unless there is no signal at all).
    static bool? CheckCmdApplied(string raw)
    {
        string c = raw.StartsWith("~") ? raw[1..] : raw;
        try
        {
            if (c.Contains("PROCTHROTTLEMIN")) return ReadPowerAcIndex("SUB_PROCESSOR", "PROCTHROTTLEMIN") == 100;
            if (c.Contains("SUB_PCIEXPRESS") && c.Contains("ASPM")) return ReadPowerAcIndex("SUB_PCIEXPRESS", "ASPM") == 0;
            if (c.Contains("duplicatescheme")) return UltimateActive();
            if (c.StartsWith("bcdedit /set disabledynamictick", StringComparison.OrdinalIgnoreCase)) return BcdDynamicTick() is { Read: true } b ? b.Value == "yes" : null;
            if (c.StartsWith("sc config", StringComparison.OrdinalIgnoreCase))
            {
                var m = Regex.Match(c, @"sc config\s+(\S+)\s+start=\s*(\S+)", RegexOptions.IgnoreCase);
                if (!m.Success) return null;
                return string.Equals(ServiceStartToken(m.Groups[1].Value), m.Groups[2].Value, StringComparison.OrdinalIgnoreCase);
            }
            if (c.StartsWith("sc stop", StringComparison.OrdinalIgnoreCase) || c.StartsWith("sc start", StringComparison.OrdinalIgnoreCase)) return null;
            if (c.Contains("TcpAckFrequency")) return NagleApplied();
            if (c.Contains("DisableDeleteNotify", StringComparison.OrdinalIgnoreCase) && c.Contains("set", StringComparison.OrdinalIgnoreCase)) return QueryFsutilDigit("DisableDeleteNotify") == "0";
            if (c.Contains("disablelastaccess", StringComparison.OrdinalIgnoreCase) && c.Contains("set", StringComparison.OrdinalIgnoreCase)) return QueryFsutilDigit("disablelastaccess") == "1";
            if (c.Trim().Equals("powercfg -h off", StringComparison.OrdinalIgnoreCase)) return !HibernateOn();
            return null;
        }
        catch { return null; }
    }

    public static bool IsApplied(Tweak t)
    {
        try
        {
            foreach (var r in t.Reg) if (!RegMatches(r)) return false;
            bool anySignal = t.Reg.Count > 0;
            foreach (var c in t.ApplyCmds)
            {
                var v = CheckCmdApplied(c);
                if (v == false) return false;
                if (v == true) anySignal = true;
            }
            if (!anySignal) return cmdBackup.ContainsKey(MarkKey(t)); // e.g. hibernation: Engine marker
            return true;
        }
        catch { return false; }
    }

    // ── System refresh (instant mouse) ──
    const int SPI_SETMOUSE = 0x0004;
    const int SPIF_SENDCHANGE = 0x02;
    const int WM_SETTINGCHANGE = 0x001A;
    static readonly IntPtr HwndBroadcast = new(0xFFFF);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SystemParametersInfo(int uiAction, int uiParam, int[]? pvParam, int fWinIni);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    static extern IntPtr SendMessageTimeout(IntPtr hWnd, int msg, IntPtr wParam, string? lParam, int fuFlags, int uTimeout, out IntPtr result);

    static void RefreshSystem(bool mouseTouched, Action<string> L)
    {
        // Mouse values apply instantly via SPI_SETMOUSE
        // (pvParam = {threshold1, threshold2, speed}); the rest is broadcast via
        // WM_SETTINGCHANGE. Visual effects/HAGS/bcdedit may still need
        // sign-out or restart (the catalog flags it with “restart”).
        if (mouseTouched)
        {
            try
            {
                var (root, sub) = Resolve(@"HKCU\Control Panel\Mouse");
                using var k = root.OpenSubKey(sub, false);
                long G(string n)
                {
                    try { return Convert.ToInt64(Convert.ToString(k?.GetValue(n), CultureInfo.InvariantCulture) ?? "0", CultureInfo.InvariantCulture); }
                    catch { return 0; }
                }
                int[] vals = { (int)G("MouseThreshold1"), (int)G("MouseThreshold2"), (int)G("MouseSpeed") };
                if (SystemParametersInfo(SPI_SETMOUSE, 0, vals, SPIF_SENDCHANGE))
                    L("   (mouse applied instantly, no sign-out needed)");
            }
            catch { } // best-effort
        }
        try { SendMessageTimeout(HwndBroadcast, WM_SETTINGCHANGE, IntPtr.Zero, null, 0x0002, 2000, out _); } catch { }
    }

    /// “ps:” = PowerShell (via -EncodedCommand Unicode: no quoting
    /// or special-character issues), otherwise cmd.exe. Returns code + output.
    public static CmdResult Run(string cmd, int timeoutMs = 120000)
    {
        // Full paths and System32 as working folder: we run elevated, and Windows looks for
        // programs next to the .exe and in the current folder first (e.g. a fake cmd.exe in Downloads).
        string sys = Environment.SystemDirectory;
        ProcessStartInfo psi = cmd.StartsWith("ps:", StringComparison.Ordinal)
            ? new(Path.Combine(sys, @"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand "
                + Convert.ToBase64String(Encoding.Unicode.GetBytes("$ProgressPreference='SilentlyContinue'; $ErrorActionPreference='Stop'; try { " + cmd[3..]
                    + "\n} catch { [Console]::Error.WriteLine($_); exit 1 }"))) // plain text: by default errors arrive as CLIXML
            : new(Path.Combine(sys, "cmd.exe"), "/d /c " + cmd);
        psi.WorkingDirectory = sys;
        psi.CreateNoWindow = true; psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
        psi.RedirectStandardInput = true; // closed below: a command asking for input ends instead of hanging
        psi.StandardOutputEncoding = psi.StandardErrorEncoding = OemEncoding;
        using var p = new Process { StartInfo = psi };
        var so = new StringBuilder(); var se = new StringBuilder();
        // Not disposed on purpose: a grandchild can hold the pipe open and fire these callbacks after
        // we return, and an ObjectDisposedException on that thread would kill the app.
        var soDone = new ManualResetEventSlim(); var seDone = new ManualResetEventSlim();
        p.OutputDataReceived += (_, e) => { if (e.Data == null) soDone.Set(); else lock (so) so.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data == null) seDone.Set(); else lock (se) se.AppendLine(e.Data); };
        p.Start();
        // Async reads on BOTH streams: avoids the classic stdout/stderr deadlock.
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        try { p.StandardInput.Close(); } catch (IOException) { }
        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException($"Command took longer than {timeoutMs / 1000} s: {Short(cmd, 120)}");
        }
        soDone.Wait(5000); seDone.Wait(5000);
        string body;
        lock (so) lock (se) body = (so.ToString() + se.ToString()).Trim();
        return new(p.ExitCode, body);
    }

    [DllImport("kernel32.dll")] static extern int GetOEMCP();
    // Console tools write in the OEM code page; read as UTF-8, “Máximo rendimiento” arrives garbled.
    static readonly Encoding OemEncoding = GetOem();
    static Encoding GetOem()
    {
        try { return CodePagesEncodingProvider.Instance.GetEncoding(GetOEMCP()) ?? Encoding.GetEncoding(GetOEMCP()); }
        catch { return Encoding.UTF8; }
    }

    // Creates the point and CHECKS the result. Temporarily lifts the 1-point-per-24h limit
    // and restores it as it was (it used to stay changed forever).
    const string PS_RESTORE = @"$k='HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore'
$old=(Get-ItemProperty $k -Name SystemRestorePointCreationFrequency -ErrorAction SilentlyContinue).SystemRestorePointCreationFrequency
Set-ItemProperty $k SystemRestorePointCreationFrequency 0 -Type DWord
try {
  Enable-ComputerRestore -Drive ""$env:SystemDrive\"" -ErrorAction Stop
  Checkpoint-Computer -Description 'FrameForge' -RestorePointType MODIFY_SETTINGS -ErrorAction Stop
} finally {
  if ($null -eq $old) { Remove-ItemProperty $k SystemRestorePointCreationFrequency -ErrorAction SilentlyContinue }
  else { Set-ItemProperty $k SystemRestorePointCreationFrequency $old -Type DWord }
}";
    public static CmdResult RestorePoint() => Run("ps:" + PS_RESTORE, 300000);

    public static long Clean()
    {
        // Recent files may be in use by an installer or a running program even if they are not locked.
        var cutoff = DateTime.UtcNow.AddDays(-1);
        long freed = CleanDir(Path.GetTempPath(), cutoff)
            + CleanDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"), cutoff);
        try { Run("ipconfig /flushdns"); } catch { }
        return freed;
    }

    internal static long CleanDir(string dir, DateTime cutoffUtc)
    {
        long freed = 0;
        // IgnoreInaccessible: EnumerateFiles used to throw on protected folders and abort the whole cleanup.
        // (System.IO qualified: System.Management brings another EnumerationOptions.)
        var opt = new System.IO.EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
        // Single-file .NET apps (this one included) keep their native libraries here and load them on demand.
        string dotnet = Path.Combine(dir, ".net") + Path.DirectorySeparatorChar;
        bool Old(FileSystemInfo i) => i.LastWriteTimeUtc < cutoffUtc && i.CreationTimeUtc < cutoffUtc;
        bool Keep(string p) => (p + Path.DirectorySeparatorChar).StartsWith(dotnet, StringComparison.OrdinalIgnoreCase);
        try
        {
            if (!Directory.Exists(dir)) return 0;
            // Age is read up front: deleting a folder's files updates the folder's own date.
            var folders = new DirectoryInfo(dir).EnumerateDirectories("*", opt).Where(d => !Keep(d.FullName) && Old(d)).Select(d => d.FullName).ToList();
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", opt))
                try { if (Keep(f.FullName) || !Old(f)) continue; long l = f.Length; f.Delete(); freed += l; } catch { }
            // Deepest first and not recursive: only folders that ended up empty go away.
            foreach (var d in folders.OrderByDescending(d => d.Length)) try { Directory.Delete(d, false); } catch { }
        }
        catch { } // one unreadable temp folder must not abort the rest
        return freed;
    }

    const string LayersKey = @"HKCU\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
    public static Tweak GameTweak(string exe, bool cpuPriority = true)
    {
        var name = Path.GetFileName(exe);
        // High-performance GPU (key on dual-GPU laptops) + FSO disabled
        // + High priority. Engine.Apply handles the 32/64-bit IFEO mirror.
        var t = new Tweak { Category = "Specific game", Name = exe }; // Name = full path: the “applied” marker can't collide between two games with the same .exe
        t.Reg.Add(new(@"HKCU\Software\Microsoft\DirectX\UserGpuPreferences", exe, "GpuPreference=2;", RegistryValueKind.String, Merge.Pairs));
        t.Reg.Add(new(LayersKey, exe, "~ DISABLEDXMAXIMIZEDWINDOWEDMODE", RegistryValueKind.String, Merge.Flags));
        if (cpuPriority) t.Reg.Add(new(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\" + name + @"\PerfOptions", "CpuPriorityClass", 3));
        return t;
    }

    // Engine self-test with a temporary key (HKCU\Software\FrameForgeTests,
    // redirected to the interactive user if elevated with another account). Used by the
    // “Self-test” button and `FrameForge.exe --selftest`. Cleans up everything when done.
    public static bool SelfTest(Action<string> log) { lock (OpLock) return SelfTestCore(SafeLog(log)); }
    static bool SelfTestCore(Action<string> log)
    {
        const string Base = @"HKCU\Software\FrameForgeTests";
        bool ok = true;
        void Check(bool cond, string msg) { log((cond ? "  [OK] " : "  [FAIL] ") + msg); if (!cond) ok = false; }
        var t = new Tweak { Category = "test", Name = "selftest", Description = "test", Risk = Risk.Safe, Recommended = false };
        t.D(Base, "PruebaDWord", 123).S(Base, "PruebaString", "hola ñ").Q(Base + @"\Sub", "PruebaQWord", 9876543210L)
            .B(Base, "PruebaBinary", new byte[] { 1, 2, 3, 255 }).B(Base, "PruebaPrevio", new byte[] { 1, 2 });
        void Wipe() { try { var (r, s) = Resolve(Base); r.DeleteSubKeyTree(s, false); } catch { } }
        log("Engine self-test (temporary HKCU\\Software\\FrameForgeTests key)…");
        try
        {
            Wipe();
            { var (pr, ps) = Resolve(Base); using var pk = pr.CreateSubKey(ps, true); pk.SetValue("PruebaPrevio", new byte[] { 9, 8, 7 }, RegistryValueKind.Binary); }
            Apply(t, m => log("  " + m));
            Check(IsApplied(t), "written values are detected as “applied”");
            Check(ParseDword("-1", "test") == -1, "DWORD -1 (NetworkThrottlingIndex) restores as -1");
            var r = Run("echo selftest-ok");
            Check(r.ExitCode == 0 && r.Output.Contains("selftest-ok"), "Engine.Run executes commands and captures output");
            Check(Run("cmd /c exit 42").ExitCode == 42, "Engine.Run propagates the exit code (42)");
            Check(SubstituteOrig("x {orig:Missing:def}", new List<string>()) == "x def", "missing backup falls back to the documented typical value");
            // Informational powercfg reads (never fail the test: they depend on the Windows edition/language).
            try { log("  [INFO] active scheme: " + ActiveScheme().Guid); var pm = ReadPowerAcIndex("SUB_PROCESSOR", "PROCTHROTTLEMIN"); log("  [INFO] PROCTHROTTLEMIN (AC) read: " + (pm?.ToString() ?? "not available")); }
            catch (Exception ex) { log("  [INFO] powercfg: " + ex.Message); }
            Revert(t, m => log("  " + m));
            var (root, sub) = Resolve(Base);
            using var k = root.OpenSubKey(sub, false);
            // DeleteValue removes VALUES (empty keys may remain, as Windows does): values are checked.
            using var ks = k?.OpenSubKey("Sub", false);
            Check(k == null || k.GetValue("PruebaDWord") == null, "revert removes the DWord test value");
            Check(k == null || k.GetValue("PruebaString") == null, "revert removes the String test value");
            Check(ks == null || ks.GetValue("PruebaQWord") == null, "revert removes the QWord test value");
            Check(k == null || k.GetValue("PruebaBinary") == null, "revert removes the binary test value");
            Check(k?.GetValue("PruebaPrevio") is byte[] pv && pv.SequenceEqual(new byte[] { 9, 8, 7 }), "revert restores a PRE-EXISTING binary value byte for byte");
            Check(!HasBackup(t), "the test backup is consumed on revert");
        }
        catch (Exception ex) { log("  [FAIL] exception: " + ex.Message); ok = false; }
        finally { try { Revert(t, _ => { }); } catch { } Wipe(); }
        log(ok ? "Self-test passed." : "Self-test FAILED (see lines above).");
        return ok;
    }
}
