using Hn.Backend;
using Hn.Backend.Runtime;

if (args.Length > 0 && args[0] == "--conversion-lock-holder")
{
    return await ConversionLockHolder.RunAsync(args).ConfigureAwait(false);
}

if (args.Length > 0 && args[0] is "--sqlite-backup" or "--sqlite-integrity")
{
    return await SqliteBackupTool.RunAsync(args).ConfigureAwait(false);
}

if (args.Length > 0 && args[0] == "--migrate-python-db")
{
    return await Hn.Backend.Runtime.PythonDbMigrator.RunAsync(args).ConfigureAwait(false);
}

var app = BackendApplication.Create(args);
await app.RunAsync().ConfigureAwait(false);
return 0;

public partial class Program;
