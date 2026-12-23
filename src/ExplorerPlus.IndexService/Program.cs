using System.Security.AccessControl;
using System.Security.Principal;
using ExplorerPlus.Indexing;

namespace ExplorerPlus.IndexService;

public static class Program
{
    /// <summary>
    /// <c>--service</c>: started by the service manager. <c>--console</c>: the same work in a normal (elevated) process,
    /// until Ctrl+C or the process is ended, for debugging; a folder after it keeps the saved index there. <c>--install</c> / <c>--uninstall</c>: run elevated by
    /// Explorer+; exit code 0 on success, otherwise a Win32 error code.
    /// </summary>
    public static int Main(string[] args)
    {
        var mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        try
        {
            switch (mode)
            {
                case "--service":
                    return ServiceRunner.Run();
                case "--console":
                    using (var stop = new ManualResetEventSlim())
                    {
                        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
                        using var worker = Worker.Start(args.Length > 1 ? args[1] : null);
                        stop.Wait();
                    }
                    return 0;
                case "--install":
                    return ServiceInstaller.Install();
                case "--uninstall":
                    return ServiceInstaller.Uninstall();
                default:
                    return 87; // ERROR_INVALID_PARAMETER
            }
        }
        catch (Exception ex)
        {
            Log.Write($"{mode} failed: {ex}");
            return ex.HResult & 0xFFFF;
        }
    }
}

/// <summary>The running index: the volumes and the pipe that serves them.</summary>
internal sealed class Worker : IDisposable
{
    private readonly IndexHost _host;
    private readonly PipeServer _pipe;

    private Worker(string? snapshotFolder)
    {
        _host = new IndexHost(snapshotFolder);
        _pipe = new PipeServer(_host);
    }

    public static Worker Start(string? snapshotFolder)
    {
        VolumeReader.Log = Log.Write;
        IndexHost.Log = Log.Write;
        var worker = new Worker(snapshotFolder);
        worker._host.Start();
        worker._pipe.Start();
        Log.Write($"Started, version {IndexProtocol.Version}");
        return worker;
    }

    public void Release(string volume) => _host.Release(volume);

    public void Dispose()
    {
        _pipe.Dispose();
        _host.Dispose();
        Log.Write("Stopped");
    }
}

internal static class Log
{
    private static readonly Lock Gate = new();

    // Next to the service under Program Files: a folder users can't write to, so nobody can plant a link where
    // LocalSystem writes.
    public static string Folder => IndexClient.InstallFolder;

    // the saved indexes hold every file name on the PC, so only the system and administrators may read them
    public static string? SnapshotFolder()
    {
        try
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var who in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(who, null), FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            var folder = new DirectoryInfo(Path.Combine(Folder, "index"));
            if (folder.Exists) folder.SetAccessControl(security);
            else folder.Create(security);
            return folder.FullName;
        }
        catch (Exception ex)
        {
            Write($"No folder for the saved index: {ex.Message}");
            return null;
        }
    }

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Folder);
                var file = Path.Combine(Folder, "service.log");
                if (File.Exists(file) && new FileInfo(file).Length > 1 << 20) File.Delete(file);
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
