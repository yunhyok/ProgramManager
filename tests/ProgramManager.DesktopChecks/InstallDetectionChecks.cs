using Microsoft.Win32;
using ProgramManager;
using ProgramManager.Core;
using System.Diagnostics;

/// <summary>
/// Detection checked against real setup programs: installs the sample installers that
/// scripts\test-install-detection.ps1 builds, reads what they wrote, and removes them again.
/// Unlike every other check this changes the machine, so it only runs where that script allows it.
/// </summary>
internal static class InstallDetectionChecks
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{6F0B8E0E-5D0B-4F62-9C61-6F1B5E7B2A11}_is1";
    private const string RecordKey = "CurrentUser|Registry32|{6F0B8E0E-5D0B-4F62-9C61-6F1B5E7B2A11}_is1";

    public static void Run(string fixtures)
    {
        if (Environment.GetEnvironmentVariable("PROGRAM_MANAGER_REAL_INSTALL_CHECK") != "1")
            throw new InvalidOperationException("This check installs and removes sample programs. Run it through scripts\\test-install-detection.ps1.");
        var first = Path.Combine(fixtures, "DetectionSample-Setup-2.0.0.exe");
        var second = Path.Combine(fixtures, "DetectionSample-Setup-2.1.0.exe");
        Assert(File.Exists(first) && File.Exists(second), "sample installers are built");
        Assert(Installed() is null, "the sample program is not installed before the check");
        AppRelease Release(string version, string file) => new() { Version = version, Platform = Platforms.Current, FileName = file };
        // Neither the repository nor the setup file is named like the product ("Fixture Tool Suite").
        var app = new CatalogApp { Id = "gh-detection-sample-0a1b2c3d", Name = "detection-sample", GitHubRepository = "owner/detection-sample", Releases = [Release("2.0.0", Path.GetFileName(first))] };
        try
        {
            // First installation. The packaging still says 1.4.0 although the release is 2.0.0, there is no
            // UninstallDisplayIcon, and the record title is the compiler's default.
            var evidence = InstalledPrograms.Read().Evidence(app.Releases[0], first);
            Console.WriteLine("setup file declares: " + string.Join(" | ", evidence.Names));
            Assert(evidence.Names.Contains("Fixture Tool Suite"), "the setup file's version resource names the product");
            Setup(first, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LANG=english");
            var inventory = InstalledPrograms.Read();
            var record = inventory.Entries.SingleOrDefault(e => e.Key == RecordKey);
            Assert(record != null, "the uninstall record is read under the key detection stores");
            Console.WriteLine($"record after first setup: \"{record!.Name}\" version={record.Version} location={record.Location} stamp={record.Stamp}");
            Assert(record.Stamp != 0 && record.Version == "1.4.0" && Directory.Exists(record.Location), "record time, version and install folder are read");
            var program = Path.Combine(record.Location, "Fixture Tool.exe");
            Assert(File.Exists(program), "the sample program is installed");
            var detection = inventory.Detect(app, null, evidence);
            Assert(detection.Fresh && detection.Program != null && detection.Reason.Length == 0, "the record written by setup is found: " + detection.Reason);
            var found = detection.Program!;
            Assert(found.InstallationKey == RecordKey && found.InstalledVersion == "1.4.0" && InstalledPrograms.Executable(found.Path).Equals(program, StringComparison.OrdinalIgnoreCase), "path, record and reported version are detected: " + found.Path);
            Assert(InstalledPrograms.ConfirmedVersion(detection, app.Releases[0], 0) == "2.0.0", "the completed setup confirms the release version");
            Assert(inventory.Detect(app, null, WithoutNames(evidence)).Program is null, "without the name from the setup file this record is not tied to the app");
            Assert(inventory.Find(app, null, out _) is null, "without a setup run the differently named product is not assumed to be the app");

            // What refresh sees afterwards: Windows still reports 1.4.0, the confirmed 2.0.0 stays.
            var saved = AppState.Clone(found); saved.InstalledVersion = "2.0.0"; saved.VersionConfirmed = true; saved.ReportedVersion = "1.4.0";
            var refreshed = InstalledPrograms.Read().Find(app, saved, out _);
            Assert(refreshed?.InstalledVersion == "1.4.0", "refresh reads the reported version through the stored record");
            InstalledPrograms.KeepConfirmedVersion(refreshed!, saved);
            Assert(refreshed!.InstalledVersion == "2.0.0" && refreshed.VersionConfirmed, "the confirmed version survives a refresh");

            // Update in Korean: the title carries the localized word, a second program file is added.
            var update = new CatalogApp { Id = app.Id, Name = app.Name, GitHubRepository = app.GitHubRepository, Releases = [Release("2.1.0", Path.GetFileName(second))] };
            evidence = InstalledPrograms.Read().Evidence(update.Releases[0], second);
            Setup(second, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LANG=korean");
            inventory = InstalledPrograms.Read();
            var updated = inventory.Entries.Single(e => e.Key == RecordKey);
            Console.WriteLine($"record after update: \"{updated.Name}\" version={updated.Version} stamp={updated.Stamp}");
            Assert(updated.Name == "Fixture Tool Suite 버전 2.1.0" && updated.Version == "2.1.0" && updated.Stamp != record.Stamp, "the update rewrote the record with the Korean title");
            detection = inventory.Detect(update, saved, evidence);
            Assert(detection.Fresh && detection.Program?.Id == saved.Id && detection.Program.InstalledVersion == "2.1.0" && InstalledPrograms.ConfirmedVersion(detection, update.Releases[0], 0) == "2.1.0", "the update is found through the registered record: " + detection.Reason);
            Assert(InstalledPrograms.Executable(detection.Program!.Path).Equals(program, StringComparison.OrdinalIgnoreCase), "the program file is still the right one of two");

            // Without a setup run (linking an existing installation): by name, with the localized title.
            var named = inventory.Find(new CatalogApp { Id = "named", Name = "fixture-tool-suite" }, null, out var reason);
            Assert(named?.InstallationKey == RecordKey && InstalledPrograms.Executable(named.Path).Equals(program, StringComparison.OrdinalIgnoreCase), "an app named like the product is linked despite the version word in the title: " + reason);
            var packaged = inventory.Find(new CatalogApp { Id = "packaged", Name = "suite", Releases = [Release("2.1.0", "FixtureToolSuite-Setup-2.1.0-x64.exe")] }, null, out reason);
            Assert(packaged?.InstallationKey == RecordKey, "an app whose setup file is named like the product is linked: " + reason);
            Assert(inventory.Find(new CatalogApp { Id = "other", Name = "fixture-tool" }, null, out _) is null, "a differently named app is not linked");
        }
        finally { Remove(); }
        Assert(Installed() is null && InstalledPrograms.Read().Entries.All(e => e.Key != RecordKey), "the sample program is removed again");
        Console.WriteLine("PASS: real setup programs — record time, default and Korean titles, setup-declared name, stale packaging version, update and removal");
    }

    private static InstallEvidence WithoutNames(InstallEvidence evidence)
    {
        var copy = new InstallEvidence { Version = "0.0.1" };
        foreach (var pair in evidence.Before) copy.Before[pair.Key] = pair.Value;
        return copy;
    }

    private static string? Installed() => Value("UninstallString");

    private static string? Value(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
        return key?.GetValue(name) as string;
    }

    private static void Setup(string file, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false }) ?? throw new InvalidOperationException("Cannot start " + file);
        if (!process.WaitForExit(180000)) { process.Kill(); throw new InvalidOperationException("Timed out: " + file); }
        Assert(process.ExitCode == 0, Path.GetFileName(file) + " exit code " + process.ExitCode);
    }

    private static void Remove()
    {
        var uninstaller = Installed()?.Trim('"');
        if (uninstaller is null || !File.Exists(uninstaller)) return;
        var folder = Path.GetDirectoryName(uninstaller)!;
        Setup(uninstaller, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART");
        // The uninstaller hands over to a copy of itself and can return before that copy has finished, so wait for
        // the record, the uninstaller and the folder to go before anything installs there again.
        for (var wait = 0; wait < 600 && (Installed() != null || File.Exists(uninstaller)); wait++) Thread.Sleep(100);
        for (var wait = 0; wait < 100 && Directory.Exists(folder); wait++) Thread.Sleep(100);
        Assert(!File.Exists(uninstaller) && !File.Exists(Path.Combine(folder, "Fixture Tool.exe")), "the sample program files are removed");
    }

    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException("Install detection: " + message); }
}
