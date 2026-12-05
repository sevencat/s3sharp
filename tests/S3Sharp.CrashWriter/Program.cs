using System.Globalization;
using S3Sharp.Storage.Metadata;

// Test helper for the durability suite: writes settings one group commit at a time and reports
// every acknowledged commit on stdout. The durability test kills this process without warning
// and then checks that the database reopens with every reported write present.
//
// usage: S3Sharp.CrashWriter <database path>

if (args.Length != 1)
{
    Console.Error.WriteLine("usage: S3Sharp.CrashWriter <database path>");
    return 2;
}

const string Payload = "-0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

var database = new MetadataDatabase(args[0]);
database.Migrate();

await using var store = new MetadataStore(
    database,
    new MetaWriterOptions { CoalescingWindow = TimeSpan.Zero });

for (var counter = 0; ; counter++)
{
    var name = "crash-" + counter.ToString("D6", CultureInfo.InvariantCulture);
    await store.SetSettingAsync(name, name + Payload, counter).ConfigureAwait(false);

    // Flushed per line so the parent knows exactly which commit is durable before it kills us.
    Console.Out.WriteLine(counter.ToString(CultureInfo.InvariantCulture));
    Console.Out.Flush();
}
