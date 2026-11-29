using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Translator;

internal static class UpdateInstaller
{
    internal const string ApplyArgument = "--apply-portable-update";
    internal const string StagedExecutable = "next.exe";
    private const string Executable = "3MFTranslator.exe";
    private const string FolderPrefix = ".3mftranslator-update-";
    private const string Worker = "updater.exe";
    private const string Backup = "previous.exe";
    private const string Completed = "finished";

    internal static string CreateStagingDirectory()
    {
        if (!AppUpdates.CanInstall)
            throw new InvalidOperationException("Update installation requires the portable release.");
        string parent = Path.GetDirectoryName(Environment.ProcessPath!)!;
        return Directory.CreateDirectory(Path.Combine(parent, FolderPrefix + Guid.NewGuid().ToString("N"))).FullName;
    }

    internal static void StartWorker(string directory, Version version)
    {
        using Process current = Process.GetCurrentProcess();
        string worker = Path.Combine(directory, Worker);
        File.Copy(Environment.ProcessPath!, worker);
        var start = new ProcessStartInfo(worker) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(ApplyArgument);
        start.ArgumentList.Add(current.Id.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(current.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(version.ToString());
        using Process child = Process.Start(start) ?? throw new InvalidOperationException("The updater could not start.");
    }

    internal static int Apply(string pidText, string startedText, string versionText)
    {
        string workerPath = Environment.ProcessPath!;
        string? directory = Path.GetDirectoryName(workerPath);
        if (!Path.GetFileName(workerPath).Equals(Worker, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(typeof(UpdateInstaller).Assembly.Location) || directory is null ||
            !IsStagingDirectory(directory) || !int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) ||
            !long.TryParse(startedText, NumberStyles.None, CultureInfo.InvariantCulture, out long started) ||
            !Version.TryParse(versionText, out Version? version) || version <= AppUpdates.InstalledVersion)
            return 2;

        string target = Path.Combine(Path.GetDirectoryName(directory)!, Executable);
        string next = Path.Combine(directory, StagedExecutable);
        string backup = Path.Combine(directory, Backup);
        try
        {
            WaitForOriginal(pid, started, target);
            string identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.ToUpperInvariant())));
            using var gate = new Mutex(false, $"Local\\3MFTranslatorUpdate-{identity}");
            if (!Enter(gate))
                throw new IOException("Another update is already being installed.");
            try
            {
                ReplaceAndRestart(target, next, backup, AppUpdates.InstalledVersion, version);
                MarkCompleted(directory);
                return 0;
            }
            finally
            {
                gate.ReleaseMutex();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or Win32Exception)
        {
            bool backupAvailable = File.Exists(backup);
            if (!backupAvailable && File.Exists(target))
                MarkCompleted(directory);
            string detail = backupAvailable
                ? T($"The previous executable is available at {backup}.", $"L’eseguibile precedente è disponibile in {backup}.")
                : T("You can reopen the installed application.", "Puoi riaprire l’applicazione installata.");
            MessageBox.Show(T("The update could not be installed. ", "Non è stato possibile installare l’aggiornamento. ") +
                detail + Environment.NewLine + error.Message, "3MF Translator", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
    }

    internal static void ReplaceAndRestart(string target, string next, string backup, Version installed, Version expected)
    {
        if (ReadFileVersion(target) != installed || ReadFileVersion(next) != expected)
            throw new InvalidDataException("The executable version changed during the update.");
        try
        {
            File.Replace(next, target, backup);
        }
        catch
        {
            if (!File.Exists(target) && File.Exists(backup))
                File.Move(backup, target);
            throw;
        }
        try
        {
            using Process child = StartApp(target);
            if (child.WaitForExit(2500) && child.ExitCode != 0)
                throw new InvalidOperationException("The updated application did not start.");
        }
        catch
        {
            File.Replace(backup, target, null);
            using Process original = StartApp(target);
            throw;
        }
    }

    private static void WaitForOriginal(int pid, long started, string target)
    {
        Process original;
        try { original = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; }
        using (original)
        {
            if (original.HasExited || original.StartTime.ToUniversalTime().Ticks != started)
                return;
            try
            {
                if (!string.Equals(original.MainModule?.FileName, target, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The update was not started by the installed application.");
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception && original.HasExited)
            {
                return;
            }
            if (!original.WaitForExit(30000))
                throw new IOException("The application did not close in time for the update.");
        }
    }

    private static bool Enter(Mutex gate)
    {
        try { return gate.WaitOne(TimeSpan.FromSeconds(10)); }
        catch (AbandonedMutexException) { return true; }
    }

    private static Process StartApp(string path) => Process.Start(new ProcessStartInfo(path)
    {
        UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)!
    }) ?? throw new InvalidOperationException("The application could not be restarted.");

    private static Version ReadFileVersion(string path)
    {
        if (!Version.TryParse(FileVersionInfo.GetVersionInfo(path).FileVersion, out Version? version))
            throw new InvalidDataException("An update executable has no version information.");
        return version.Revision == 0 ? new Version(version.Major, version.Minor, version.Build) : version;
    }

    private static bool IsStagingDirectory(string directory)
    {
        string name = Path.GetFileName(directory);
        return name.StartsWith(FolderPrefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(name[FolderPrefix.Length..], "N", out _) &&
            (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0;
    }

    private static void MarkCompleted(string directory)
    {
        try { File.WriteAllText(Path.Combine(directory, Completed), ""); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static void CleanStagingDirectory(string directory)
    {
        try
        {
            if (!IsStagingDirectory(directory))
                return;
            foreach (string file in new[] { Worker, StagedExecutable, Backup, "package.zip", Completed })
                File.Delete(Path.Combine(directory, file));
            Directory.Delete(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static async Task CleanCompletedUpdates()
    {
        if (!AppUpdates.CanInstall)
            return;
        // The restarted app may open before the updater releases its executable.
        await Task.Delay(4000).ConfigureAwait(false);
        try
        {
            foreach (string directory in Directory.EnumerateDirectories(Path.GetDirectoryName(Environment.ProcessPath!)!, FolderPrefix + "*"))
                if (File.Exists(Path.Combine(directory, Completed)))
                    CleanStagingDirectory(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
