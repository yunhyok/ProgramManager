using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using ProgramManager;
using ProgramManager.Core;

// Faults that left the app unusable or cut a registered program off from its distributed app.
internal static class StabilityChecks
{
    public static void Run(string root)
    {
        Exit(root);
        SavedToken();
        RegisterAgain(root);
        InstallerElevation(root);
        Console.WriteLine("PASS: exit after the window closes; unusable saved GitHub token is a sign-in problem; registering a registered file again keeps its distributed-app link; catalog installers request administrator elevation");
    }

    // Program.Main holds the window in a using statement, so it is disposed again after closing has already disposed it.
    private static void Exit(string root)
    {
        var state = new AppState(Path.Combine(root, "exit"));
        state.Settings.ManagerAutoCheck = state.Settings.AppAutoCheck = false;
        var form = new MainForm(state, false);
        _ = form.Handle; // The window exists without being shown, as when the app starts in the tray.
        typeof(MainForm).GetField("_quitting", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(form, true);
        form.Close();
        Assert(form.IsDisposed, "closing the main window disposes it");
        form.Dispose();
    }

    private static void SavedToken()
    {
        // A token with white space in it, text that is not protected data, and protected data of another account.
        foreach (var saved in new[] { Secrets.Protect("two words"), "not base64", Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }) })
        {
            try { GitHubCredentials.CreateAsync(new UserSettings { GitHubTokenProtected = saved }, CancellationToken.None).GetAwaiter().GetResult().Dispose(); }
            catch (InvalidOperationException) { continue; } // The kind of failure the host start treats as "check the GitHub sign-in".
            throw new InvalidOperationException("an unusable saved token must be reported as a sign-in problem");
        }
        GitHubCredentials.CreateAsync(new UserSettings { GitHubTokenProtected = Secrets.Protect("fixture-token") }, CancellationToken.None).GetAwaiter().GetResult().Dispose();
        GitHubCredentials.ValidateToken("fixture-token");
        foreach (var token in new[] { "two words", "line\nbreak", "tab\tinside" })
        {
            try { GitHubCredentials.ValidateToken(token); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("a token with white space must be refused before it is saved");
        }
    }

    private static void RegisterAgain(string root)
    {
        var folder = Path.Combine(root, "register-again");
        var state = new AppState(folder);
        var path = Path.Combine(folder, "Sample Tool.exe");
        File.WriteAllBytes(path, new byte[] { 0x4d, 0x5a }); // Registered test files are never executed.
        var linked = state.SaveProgram(new LocalProgram
        {
            Name = "Sample Tool", Path = path, InstalledVersion = "1.0", CatalogId = "sample-tool", HostFingerprint = new string('A', 64),
            InstalledPlatform = "win10-x64", InstallationKey = "CurrentUser|Registry64|Sample Tool"
        });
        // What "+ 프로그램 등록" or a dropped file saves: a new entry for the same file that knows nothing about the distributed app.
        var again = state.SaveProgram(new LocalProgram { Name = "My name for it", Path = path, InstalledVersion = "1.1", VersionConfirmed = true });
        Assert(state.Settings.Programs.Count == 1 && again.Id == linked.Id && again.Name == "My name for it" && again.InstalledVersion == "1.1" && again.VersionConfirmed, "registering a registered file again edits that entry");
        Assert(again.CatalogId == "sample-tool" && again.HostFingerprint == linked.HostFingerprint && again.InstalledPlatform == "win10-x64" && again.InstallationKey == linked.InstallationKey, "the entry keeps its link to the distributed app");
        var moved = state.SaveProgram(new LocalProgram { Id = linked.Id, Name = "My name for it", Path = path, InstalledVersion = "1.1" });
        Assert(moved.CatalogId.Length == 0 && moved.InstallationKey.Length == 0, "an edit of the entry itself still decides these fields");
    }

    private static void InstallerElevation(string root)
    {
        var folder = Path.Combine(root, "installer 한글 & spaces");
        var exe = Path.Combine(folder, "sample-1.0.0-win10-x64-AABBCCDDEEFF.exe");
        var msi = Path.Combine(folder, "sample-1.0.0-win10-x64-AABBCCDDEEFF.msi");
        var exeStart = MainForm.InstallerStartInfo(exe);
        Assert(exeStart.FileName == exe && exeStart.Arguments == "" && exeStart.UseShellExecute && exeStart.Verb == "runas" && exeStart.WorkingDirectory == folder,
            "EXE catalog installer launches through shell with runas elevation");
        var msiStart = MainForm.InstallerStartInfo(msi);
        var msiexec = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe");
        Assert(msiStart.FileName.Equals(msiexec, StringComparison.OrdinalIgnoreCase) && msiStart.Arguments == "/i \"" + msi + "\"" && msiStart.UseShellExecute && msiStart.Verb == "runas" && msiStart.WorkingDirectory == folder,
            "MSI catalog installer launches msiexec through shell with runas elevation");

        foreach (var invalid in new[] { "", "relative.exe", "C:relative.exe", Path.Combine(folder, "archive.zip"), Path.Combine(folder, "script.bat"), exe + "\" /s", exe + "\r\n" })
        {
            var rejected = false;
            try { MainForm.InstallerStartInfo(invalid); }
            catch (ArgumentException) { rejected = true; }
            Assert(rejected, "invalid installer path rejected: " + invalid);
        }

        ProcessStartInfo? captured = null;
        using var current = Process.GetCurrentProcess();
        var started = MainForm.StartInstaller(exe, info => { captured = info; return current; });
        Assert(ReferenceEquals(started, current) && captured != null && captured.Verb == "runas" && captured.UseShellExecute,
            "StartInstaller forwards the elevated start info");

        var uacCancelled = false;
        try { MainForm.StartInstaller(exe, _ => throw new Win32Exception(1223)); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("관리자 권한") && ex.InnerException is Win32Exception inner && inner.NativeErrorCode == 1223) { uacCancelled = true; }
        Assert(uacCancelled, "UAC cancellation (ERROR_CANCELLED) translates to a clear Korean message");

        var otherWin32Preserved = false;
        try { MainForm.StartInstaller(exe, _ => throw new Win32Exception(2)); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2) { otherWin32Preserved = true; }
        Assert(otherWin32Preserved, "other Win32 launch errors are not masked as UAC cancellation");

        var nullRejected = false;
        try { MainForm.StartInstaller(exe, _ => null); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("시작하지 못했습니다")) { nullRejected = true; }
        Assert(nullRejected, "null Process.Start result throws an explicit error");
    }

    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
