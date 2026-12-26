using ProgramManager;
using ProgramManager.Core;

/// <summary>
/// Detection rules checked against in-memory uninstall records that point at program files already on this PC.
/// Nothing is installed, copied or written to the registry.
/// </summary>
internal static class DetectionChecks
{
    /// <param name="executable">An existing program that is the only one in its folder.</param>
    /// <param name="second">An existing program in a folder that holds several.</param>
    public static void Run(string executable, string second)
    {
        var folder = Path.GetDirectoryName(executable)!;
        var name = "Detection Example " + Guid.NewGuid().ToString("N");
        AppRelease Release(string version, string file = "") => new() { Version = version, Platform = Platforms.Current, FileName = file };
        var app = new CatalogApp { Id = "detection-example", Name = name, Releases = [Release("2.0")] };
        InstalledPrograms.Entry Record(string key, string title, string version, long stamp = 0, string? icon = null) => new() { Key = key, Name = title, Version = version, Stamp = stamp, Icon = icon ?? executable };
        InstalledPrograms Inventory(params InstalledPrograms.Entry[] records) { var inventory = new InstalledPrograms(); inventory.Entries.AddRange(records); return inventory; }

        // Inno Setup up to 6 titles the uninstall record "<name> version <version>" in the setup language; 7 uses "<name> <version>".
        foreach (var title in new[] { name + " version 1.2.3", name + " 버전 1.2.3", name + " 1.2.3", name + " v1.2.3", name + " version 1.2.3 (64-bit)", name + " 버전 1.2.3 (현재 사용자)", name + ", версия 1.2.3", name + " (wersja 1.2.3)", name + " 1.2.3 sürümü" })
        {
            var found = Inventory(Record("titled", title, "1.2.3")).Find(app, null, out var reason);
            Assert(found?.Path == executable && found.InstalledVersion == "1.2.3" && found.InstallationKey == "titled" && reason.Length == 0, "uninstall title is recognized: " + title);
        }
        Assert(Inventory(Record("other", name + " Viewer version 1.2.3", "1.2.3")).Find(app, null, out _) is null, "a longer product name is a different product");
        Assert(InstalledPrograms.Name("Encoder H264") == "encoderh264" && InstalledPrograms.Name("Tool v2") == "toolv2", "digits that belong to a name stay in it");

        // The repository is not named like the product, but the setup file of its release is.
        var packaged = new CatalogApp { Id = "gh-tools-0a1b2c3d", Name = "tools", GitHubRepository = "owner/tools", Releases = [Release("2.0", "SampleTool-Setup-2.0-x64.exe"), new AppRelease { Version = "2.0", Platform = "other", FileName = "Sample.Tool_v2.0_win7_setup.exe" }] };
        Assert(Inventory(Record("packaged", "Sample Tool version 2.0", "2.0")).Find(packaged, null, out _)?.InstallationKey == "packaged", "setup file name of a release names the installed product");
        Assert(Inventory(Record("packaged", "Setup", "2.0"), Record("x64", "x64", "2.0")).Find(new CatalogApp { Id = "generic", Name = "generic", Releases = [Release("2.0", "Setup-x64.exe")] }, null, out _) is null, "a setup file name without a product name matches nothing");

        // Evidence from one setup run: record "old" was there before, everything else is compared against it.
        var release = app.Releases[0];
        InstallEvidence Evidence(params string[] declared) { var evidence = new InstallEvidence { Version = release.Version, Names = declared }; evidence.Before["old"] = 10; return evidence; }
        var old = Record("old", "Another Product", "1.0", 10, second);

        var declaredName = Inventory(old, Record("new", "Renamed Title version 1.4", "1.4", 20)).Detect(app, null, Evidence("Renamed Title Setup", "Renamed Title"));
        Assert(declaredName.Fresh && declaredName.Program?.Path == executable && declaredName.Program.InstallationKey == "new" && declaredName.Program.InstalledVersion == "1.4", "a new record under the name the setup file declares is this setup's result");
        Assert(InstalledPrograms.ConfirmedVersion(declaredName, release, 0) == "2.0" && InstalledPrograms.ConfirmedVersion(declaredName, release, 3010) == "2.0", "a completed setup that wrote the record installed the release, whatever version its packaging reports");
        Assert(InstalledPrograms.ConfirmedVersion(declaredName, release, 1602) == "" && InstalledPrograms.ConfirmedVersion(declaredName, release, 2) == "", "a setup that did not finish confirms nothing");
        Assert(InstalledPrograms.ConfirmedVersion(declaredName, new AppRelease { Version = "2.0", Platform = Platforms.Current, FileName = "example.zip" }, 0) == "", "archives are never confirmed as installations");

        var byVersion = Inventory(old, Record("new", "Unrelated Title", "2.0", 20)).Detect(app, null, Evidence());
        Assert(byVersion.Fresh && byVersion.Program?.InstallationKey == "new", "a new record carrying exactly the installed version is this setup's result");

        var uncorroborated = Inventory(old, Record("new", "Unrelated Title", "9.9", 20)).Detect(app, null, Evidence());
        Assert(uncorroborated.Program is null && !uncorroborated.Fresh && uncorroborated.Suggestion?.Path == executable && uncorroborated.Reason.Contains("Unrelated Title"), "a new record nothing ties to the app is only suggested");
        Assert(InstalledPrograms.ConfirmedVersion(uncorroborated, release, 0) == "", "a suggestion confirms nothing");

        var untouched = Inventory(Record("old", name + " version 1.0", "1.0", 10)).Detect(app, null, Evidence());
        Assert(untouched.Program?.InstallationKey == "old" && !untouched.Fresh && InstalledPrograms.ConfirmedVersion(untouched, release, 0) == "", "an untouched record of an older version does not confirm the new one");
        var reported = Inventory(Record("old", name + " version 2.0", "2.0", 10)).Detect(app, null, Evidence());
        Assert(!reported.Fresh && InstalledPrograms.ConfirmedVersion(reported, release, 0) == "2.0", "an untouched record that reports the release version still confirms it");

        var rewritten = Inventory(Record("old", name + " version 1.0", "1.0", 30)).Detect(app, null, Evidence());
        Assert(rewritten.Fresh && InstalledPrograms.ConfirmedVersion(rewritten, release, 0) == "2.0", "a record rewritten during setup is this setup's result");

        var registered = new LocalProgram { Name = "Registered", Path = executable, InstallationKey = "old", InstalledVersion = "1.0" };
        var renamed = Inventory(Record("old", "Renamed Product", "1.0", 30)).Detect(app, registered, Evidence());
        Assert(renamed.Fresh && renamed.Program?.Id == registered.Id && renamed.Program.Name == "Registered", "the registered record rewritten by setup needs no matching name");

        var both = Inventory(Record("old", "Background Updater", "9.9", 30, second), Record("new", name + " version 1.0", "1.0", 20)).Detect(app, null, Evidence());
        Assert(both.Fresh && both.Program?.InstallationKey == "new" && both.Program.Path == executable, "of several records written, the one tied to the app is taken");
        var updater = Inventory(Record("old", "Background Updater", "9.9", 30, second), Record("kept", name + " version 1.0", "1.0", 5)).Detect(app, null, WithBefore(Evidence(), "kept", 5));
        Assert(!updater.Fresh && updater.Program?.InstallationKey == "kept" && InstalledPrograms.ConfirmedVersion(updater, release, 0) == "", "another program updating itself during setup confirms nothing");

        var twoPrograms = Inventory(Record("a", name + " version 2.0", "2.0", 20), Record("b", name + " 2.0", "2.0", 20, second)).Detect(app, null, Evidence());
        Assert(twoPrograms.Program is null && twoPrograms.Fresh && twoPrograms.Suggestion != null && twoPrograms.Reason.Contains("여러") && twoPrograms.Reason.Contains(Path.GetFileName(second)), "ambiguous results name the candidates and offer one");

        // A version confirmed by the user or by a completed setup run outranks what Windows reports until that report changes.
        LocalProgram Found(string version) => new() { Path = executable, InstalledVersion = version };
        var confirmedProgram = new LocalProgram { Path = executable, InstalledVersion = "2.0", VersionConfirmed = true };
        var kept = Found("1.4"); InstalledPrograms.KeepConfirmedVersion(kept, confirmedProgram);
        Assert(kept.InstalledVersion == "2.0" && kept.VersionConfirmed && kept.ReportedVersion == "1.4", "the first report after confirmation becomes the baseline");
        var same = Found("1.4.0"); InstalledPrograms.KeepConfirmedVersion(same, kept);
        Assert(same.InstalledVersion == "2.0" && same.VersionConfirmed && same.ReportedVersion == "1.4.0", "an unchanged report keeps the confirmed version");
        var changed = Found("1.5"); InstalledPrograms.KeepConfirmedVersion(changed, kept);
        Assert(changed.InstalledVersion == "1.5" && !changed.VersionConfirmed && changed.ReportedVersion == "", "a changed report replaces the confirmed version");
        var unknown = Found(""); InstalledPrograms.KeepConfirmedVersion(unknown, kept);
        Assert(unknown.InstalledVersion == "2.0" && unknown.VersionConfirmed && unknown.ReportedVersion == "1.4", "no report keeps the record as it is");
        var plain = Found("3.0"); InstalledPrograms.KeepConfirmedVersion(plain, new LocalProgram { Path = executable, InstalledVersion = "0.0.1" });
        Assert(plain.InstalledVersion == "3.0" && !plain.VersionConfirmed, "an unconfirmed record follows what Windows reports");
        var pinned = AppState.Clone(confirmedProgram); pinned.ReportedVersion = "1.4"; pinned.InstallationKey = "old";
        var candidate = Inventory(Record("old", name, "1.4")).Find(app, pinned, out _)!;
        Assert(candidate.InstalledVersion == "1.4" && !candidate.VersionConfirmed && candidate.ReportedVersion == "", "detection itself always returns what Windows reports");

        // A registered record that no longer exists: the program file and the names identify the installation again.
        var stale = new LocalProgram { Name = "Registered", Path = executable, InstallationKey = "gone", InstalledVersion = "1.0" };
        var relinked = Inventory(Record("current", "Whatever Title", "3.1")).Find(app, stale, out _);
        Assert(relinked?.InstallationKey == "current" && relinked.InstalledVersion == "3.1" && relinked.Id == stale.Id, "a vanished record falls back to the record of the same program file");

        // Program files: the record's icon, else its install folder, else the folder of its uninstaller.
        var located = Inventory(new InstalledPrograms.Entry { Key = "located", Name = name + " version 1.0", Version = "1.0", Location = folder + Path.DirectorySeparatorChar }).Find(app, null, out _);
        Assert(located?.Path == executable, "the only program of the install folder is taken");
        var uninstaller = "\"" + Path.Combine(folder, "unins000.exe") + "\" /SILENT";
        var derived = Inventory(new InstalledPrograms.Entry { Key = "derived", Name = name, Version = "1.0", Uninstall = uninstaller }).Detect(app, null);
        Assert(derived.Program is null && derived.Folder == folder && derived.Reason.Contains("실행 파일"), "an uninstaller's folder does not make an unnamed program the app, but is where to look");
        var titled = new CatalogApp { Id = "titled", Name = Path.GetFileNameWithoutExtension(executable), Releases = [Release("2.0")] };
        Assert(Inventory(new InstalledPrograms.Entry { Key = "derived", Name = titled.Name + " 1.0", Version = "1.0", Uninstall = uninstaller }).Find(titled, null, out _)?.Path == executable, "a program named after the app is taken from the uninstaller's folder");
        var crowded = Path.GetDirectoryName(second)!;
        var secondName = Path.GetFileNameWithoutExtension(second);
        Assert(Inventory(new InstalledPrograms.Entry { Key = "crowded", Name = "Crowded Product", Version = "1.0", Location = crowded }).Find(new CatalogApp { Id = "crowded", Name = "Crowded Product" }, null, out _) is null, "a folder with several programs and no named one stays undecided");
        Assert(Inventory(new InstalledPrograms.Entry { Key = "crowded", Name = secondName.ToUpperInvariant() + " version 1.0", Version = "1.0", Location = crowded }).Find(new CatalogApp { Id = "crowded", Name = "Crowded Product", Releases = [Release("1.0", secondName + "-setup.exe")] }, null, out _)?.Path.Equals(second, StringComparison.OrdinalIgnoreCase) == true, "the program named like the record is taken from a folder with several");
        var windowsTool = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe");
        if (File.Exists(windowsTool))
            Assert(Inventory(new InstalledPrograms.Entry { Key = "msi", Name = name, Version = "1.0", Uninstall = windowsTool + " /X{00000000-0000-0000-0000-000000000000}" }).Detect(app, null) is { Program: null, Folder: "" }, "Windows' own uninstall tools say nothing about where a product lives");

        Console.WriteLine("PASS: uninstall title forms, setup file names, setup-run evidence, confirmed versions, vanished records and program file selection");
    }

    private static InstallEvidence WithBefore(InstallEvidence evidence, string key, long stamp) { evidence.Before[key] = stamp; return evidence; }
    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException("Detection: " + message); }
}
