using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace DMARCTracker;

internal static class Program
{
    private const string SenderRegistryFileName = "dmarc_senders.csv";
    private const string MonthlyActivityFileName = "dmarc_monthly_activity.csv";
    private static readonly string[] ValidStatuses = ["pending", "approved", "blocked", "watch", "ignored"];

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        try
        {
            var config = AppConfig.Load();
            config.OutputDirectory = PromptForValidOutputDirectory(config.OutputDirectory);
            config.Save();

            if (args.Length == 0)
            {
                args = PromptForCommandArgs();
            }

            var command = args[0].Trim().ToLowerInvariant();

            if (File.Exists(args[0]))
            {
                await ProcessReportAsync(args[0], config.OutputDirectory);
                return 0;
            }

            switch (command)
            {
                case "p":
                case "process":
                    var path = args.Length >= 2 ? args[1] : PromptRequired("DMARC report path (.xml, .gz, .zip): ");
                    await ProcessReportAsync(path, config.OutputDirectory);
                    return 0;

                case "r":
                case "review":
                    var status = args.Length >= 2 ? args[1] : PromptStatus("Review which status? ");
                    ReviewSenders(config.OutputDirectory, status);
                    return 0;

                case "m":
                case "month":
                case "monthly":
                case "report":
                    var month = args.Length >= 2 ? args[1] : PromptRequired("Month to report (yyyy-MM): ");
                    GenerateMonthlyComplianceReport(config.OutputDirectory, month);
                    return 0;

                case "c":
                case "config":
                    ConfigureOutputDirectory(config);
                    return 0;

                case "h":
                case "help":
                case "--help":
                case "-h":
                    PrintHelp();
                    return 0;

                default:
                    Console.WriteLine($"Unknown command: {command}");
                    PrintHelp();
                    return 1;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static async Task ProcessReportAsync(string reportPath, string outputDirectory)
    {
        if (!File.Exists(reportPath))
        {
            throw new FileNotFoundException("The DMARC report file was not found.", reportPath);
        }

        using var extracted = ReportExtractor.ExtractXml(reportPath);
        var report = DmarcParser.Parse(extracted.XmlPath);
        var reportMonth = report.ReportBegin.ToString("yyyy-MM", CultureInfo.InvariantCulture);

        var senderRegistryPath = Path.Combine(outputDirectory, SenderRegistryFileName);
        var monthlyActivityPath = Path.Combine(outputDirectory, MonthlyActivityFileName);

        var senders = SenderRegistryCsv.Read(senderRegistryPath);
        var sendersByIp = senders.ToDictionary(r => r.SourceIp, StringComparer.OrdinalIgnoreCase);

        var activities = MonthlyActivityCsv.Read(monthlyActivityPath);
        var activitiesByKey = activities.ToDictionary(a => a.Key, StringComparer.OrdinalIgnoreCase);

        var newIpCount = 0;

        foreach (var record in report.Records)
        {
            if (!sendersByIp.TryGetValue(record.SourceIp, out var sender))
            {
                var lookup = await DnsLookup.ResolveAsync(record.SourceIp);

                sender = new SenderAggregate
                {
                    SourceIp = record.SourceIp,
                    SourceHostname = lookup,
                    SourceProvider = ProviderGuess.Guess(lookup),
                    ApprovedService = string.Empty,
                    ReviewStatus = "pending",
                    FirstSeen = report.ReportBegin,
                    LastSeen = report.ReportEnd,
                    LastFailureSeen = null,
                    Notes = string.Empty
                };

                sendersByIp[record.SourceIp] = sender;
                senders.Add(sender);
                newIpCount++;
            }
            else
            {
                sender.SourceHostname = string.IsNullOrWhiteSpace(sender.SourceHostname)
                    ? (await DnsLookup.ResolveAsync(record.SourceIp))
                    : sender.SourceHostname;
                sender.SourceProvider = string.IsNullOrWhiteSpace(sender.SourceProvider)
                    ? ProviderGuess.Guess(sender.SourceHostname)
                    : sender.SourceProvider;
            }

            UpdateCounters(sender, report, record);

            var activityKey = MonthlyActivity.CreateKey(reportMonth, record.SourceIp);
            if (!activitiesByKey.TryGetValue(activityKey, out var activity))
            {
                activity = new MonthlyActivity
                {
                    YearMonth = reportMonth,
                    SourceIp = record.SourceIp,
                    FirstSeen = report.ReportBegin,
                    LastSeen = report.ReportEnd
                };

                activitiesByKey[activityKey] = activity;
                activities.Add(activity);
            }

            UpdateCounters(activity, report, record);
        }

        SenderRegistryCsv.Write(senderRegistryPath, senders.OrderBy(r => r.ReviewStatus).ThenBy(r => r.SourceProvider).ThenBy(r => r.SourceIp));
        MonthlyActivityCsv.Write(monthlyActivityPath, activities.OrderByDescending(a => a.YearMonth).ThenBy(a => a.SourceIp));

        Console.WriteLine($"Processed: {Path.GetFileName(reportPath)}");
        Console.WriteLine($"Report ID: {report.ReportId}");
        Console.WriteLine($"Report window: {report.ReportBegin:yyyy-MM-dd} to {report.ReportEnd:yyyy-MM-dd}");
        Console.WriteLine($"Report month: {reportMonth}");
        Console.WriteLine($"Sender registry: {senderRegistryPath}");
        Console.WriteLine($"Monthly activity: {monthlyActivityPath}");
        Console.WriteLine($"Records processed: {report.Records.Count}");
        Console.WriteLine($"New source IPs: {newIpCount}");
    }

    private static void UpdateCounters(ICounterAggregate row, DmarcReport report, DmarcRecord record)
    {
        row.FirstSeen = Min(row.FirstSeen, report.ReportBegin);
        row.LastSeen = Max(row.LastSeen, report.ReportEnd);
        row.TotalMessageCount += record.Count;
        row.ReportCount += 1;

        if (record.DmarcPassed)
        {
            row.PassingMessageCount += record.Count;
        }
        else
        {
            row.FailingMessageCount += record.Count;
            row.LastFailureSeen = MaxNullable(row.LastFailureSeen, report.ReportEnd);
        }

        row.LastSpfResult = record.SpfResult;
        row.LastDkimResult = record.DkimResult;
        row.LastDisposition = record.Disposition;
        row.LastReportingOrg = report.ReportingOrg;
    }

    private static void ReviewSenders(string outputDirectory, string status)
    {
        status = NormalizeStatus(status);
        var senderRegistryPath = Path.Combine(outputDirectory, SenderRegistryFileName);
        var rows = SenderRegistryCsv.Read(senderRegistryPath);

        if (rows.Count == 0)
        {
            Console.WriteLine("No sender registry was found. Process a DMARC report first.");
            return;
        }

        var reviewed = 0;
        var changed = false;

        foreach (var row in rows.Where(r => string.Equals(r.ReviewStatus, status, StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine();
            Console.WriteLine($"IP: {row.SourceIp}");
            Console.WriteLine($"Host: {row.SourceHostname}");
            Console.WriteLine($"Provider: {row.SourceProvider}");
            Console.WriteLine($"Status: {row.ReviewStatus}");
            Console.WriteLine($"Approved service: {row.ApprovedService}");
            Console.WriteLine($"First/Last Seen: {row.FirstSeen:yyyy-MM-dd} / {row.LastSeen:yyyy-MM-dd}");
            Console.WriteLine($"Messages: {row.TotalMessageCount} | Passing: {row.PassingMessageCount} | Failing: {row.FailingMessageCount}");
            Console.WriteLine($"Last SPF/DKIM/Disposition: {row.LastSpfResult} / {row.LastDkimResult} / {row.LastDisposition}");
            Console.WriteLine($"Last Reporting Org: {row.LastReportingOrg}");
            if (!string.IsNullOrWhiteSpace(row.Notes)) Console.WriteLine($"Notes: {row.Notes}");

            Console.Write("Action [a=approved, b=blocked, w=watch, p=pending, i=ignored, s=skip, c=cancel]: ");
            var action = (Console.ReadLine() ?? string.Empty).Trim().ToLowerInvariant();

            if (action is "c" or "cancel" or "q" or "quit")
            {
                if (changed) SenderRegistryCsv.Write(senderRegistryPath, rows);
                Console.WriteLine("Review cancelled.");
                return;
            }

            var newStatus = action switch
            {
                "a" or "approved" => "approved",
                "b" or "bad" or "blocked" => "blocked",
                "w" or "watch" => "watch",
                "p" or "pending" => "pending",
                "i" or "ignored" => "ignored",
                "s" or "skip" or "" => null,
                _ => null
            };

            if (newStatus is null)
            {
                Console.WriteLine("Skipped.");
                continue;
            }

            row.ReviewStatus = newStatus;
            Console.Write("Approved service / reason (blank to keep current): ");
            var service = Console.ReadLine()?.Trim();
            if (!string.IsNullOrWhiteSpace(service)) row.ApprovedService = service;

            Console.Write("Notes (blank to keep current): ");
            var notes = Console.ReadLine()?.Trim();
            if (!string.IsNullOrWhiteSpace(notes)) row.Notes = notes;

            changed = true;
            reviewed++;
            Console.WriteLine($"Updated to {newStatus}.");
        }

        if (changed)
        {
            SenderRegistryCsv.Write(senderRegistryPath, rows.OrderBy(r => r.ReviewStatus).ThenBy(r => r.SourceProvider).ThenBy(r => r.SourceIp));
        }

        Console.WriteLine();
        Console.WriteLine($"Review complete. Updated rows: {reviewed}");
    }

    private static void GenerateMonthlyComplianceReport(string outputDirectory, string month)
    {
        month = NormalizeMonth(month);

        var senderRegistryPath = Path.Combine(outputDirectory, SenderRegistryFileName);
        var monthlyActivityPath = Path.Combine(outputDirectory, MonthlyActivityFileName);
        var senders = SenderRegistryCsv.Read(senderRegistryPath).ToDictionary(s => s.SourceIp, StringComparer.OrdinalIgnoreCase);
        var activities = MonthlyActivityCsv.Read(monthlyActivityPath)
            .Where(a => string.Equals(a.YearMonth, month, StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => senders.TryGetValue(a.SourceIp, out var sender) ? sender.ReviewStatus : "pending")
            .ThenByDescending(a => a.TotalMessageCount)
            .ToList();

        if (activities.Count == 0)
        {
            Console.WriteLine($"No DMARC activity found for {month}.");
            return;
        }

        var reportDirectory = Path.Combine(outputDirectory, "reports");
        Directory.CreateDirectory(reportDirectory);
        var reportPath = Path.Combine(reportDirectory, $"{month}_compliance.csv");

        MonthlyComplianceCsv.Write(reportPath, activities, senders);

        var pending = activities.Count(a => !senders.TryGetValue(a.SourceIp, out var sender) || sender.ReviewStatus == "pending");
        var failing = activities.Count(a => a.FailingMessageCount > 0);
        var totalMessages = activities.Sum(a => a.TotalMessageCount);

        Console.WriteLine($"Generated monthly compliance report: {reportPath}");
        Console.WriteLine($"Month: {month}");
        Console.WriteLine($"Sources seen: {activities.Count}");
        Console.WriteLine($"Messages seen: {totalMessages}");
        Console.WriteLine($"Pending sources: {pending}");
        Console.WriteLine($"Sources with failures: {failing}");
    }

    private static string PromptForValidOutputDirectory(string? current)
    {
        while (string.IsNullOrWhiteSpace(current) || !Directory.Exists(current))
        {
            if (!string.IsNullOrWhiteSpace(current))
            {
                Console.WriteLine($"Saved output directory does not exist: {current}");
            }

            Console.Write("Directory for DMARCTracker data files: ");
            current = Console.ReadLine()?.Trim().Trim('"');

            if (!string.IsNullOrWhiteSpace(current) && !Directory.Exists(current))
            {
                Console.Write("Directory does not exist. Create it? [y/N]: ");
                var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
                if (answer is "y" or "yes") Directory.CreateDirectory(current);
            }
        }

        return Path.GetFullPath(current);
    }

    private static void ConfigureOutputDirectory(AppConfig config)
    {
        Console.WriteLine($"Current output directory: {config.OutputDirectory}");
        config.OutputDirectory = PromptForValidOutputDirectory(null);
        config.Save();
        Console.WriteLine($"Saved output directory: {config.OutputDirectory}");
    }

    private static string[] PromptForCommandArgs()
    {
        Console.WriteLine("What do you want to do?");
        Console.WriteLine("  process - process a DMARC report");
        Console.WriteLine("  review  - review senders by status");
        Console.WriteLine("  month   - generate a monthly compliance report");
        Console.WriteLine("  config  - update data directory");
        Console.Write("Command: ");

        var command = (Console.ReadLine() ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(command)) return ["help"];

        if (command.Equals("process", StringComparison.OrdinalIgnoreCase) || command.Equals("p", StringComparison.OrdinalIgnoreCase))
        {
            return [command, PromptRequired("DMARC report path (.xml, .gz, .zip): ")];
        }

        if (command.Equals("review", StringComparison.OrdinalIgnoreCase) || command.Equals("r", StringComparison.OrdinalIgnoreCase))
        {
            return [command, PromptStatus("Review which status? ")];
        }

        if (command.Equals("month", StringComparison.OrdinalIgnoreCase) || command.Equals("monthly", StringComparison.OrdinalIgnoreCase) || command.Equals("m", StringComparison.OrdinalIgnoreCase) || command.Equals("report", StringComparison.OrdinalIgnoreCase))
        {
            return [command, PromptRequired("Month to report (yyyy-MM): ")];
        }

        return [command];
    }

    private static string PromptRequired(string label)
    {
        while (true)
        {
            Console.Write(label);
            var value = Console.ReadLine()?.Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
    }

    private static string PromptStatus(string label)
    {
        while (true)
        {
            Console.Write($"{label}[pending/approved/blocked/watch/ignored]: ");
            var value = Console.ReadLine()?.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(value) && ValidStatuses.Contains(value)) return value;
            Console.WriteLine("Invalid status.");
        }
    }

    private static string NormalizeStatus(string value)
    {
        value = value.Trim().ToLowerInvariant();
        if (!ValidStatuses.Contains(value)) throw new InvalidOperationException($"Invalid status: {value}");
        return value;
    }

    private static string NormalizeMonth(string value)
    {
        value = value.Trim();
        if (DateTime.TryParseExact(value, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return date.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }

        throw new InvalidOperationException("Month must be in yyyy-MM format.");
    }

    private static DateTime Min(DateTime a, DateTime b) => a == default ? b : a <= b ? a : b;
    private static DateTime Max(DateTime a, DateTime b) => a == default ? b : a >= b ? a : b;
    private static DateTime? MaxNullable(DateTime? a, DateTime b) => a.HasValue && a.Value >= b ? a : b;

    private static void PrintHelp()
    {
        Console.WriteLine("DMARCTracker");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  DMARCTracker process <report.xml|report.gz|report.zip>");
        Console.WriteLine("  DMARCTracker p <report.xml|report.gz|report.zip>");
        Console.WriteLine("  DMARCTracker <report.xml|report.gz|report.zip>");
        Console.WriteLine("  DMARCTracker review pending");
        Console.WriteLine("  DMARCTracker r pending");
        Console.WriteLine("  DMARCTracker month 2026-06");
        Console.WriteLine("  DMARCTracker m 2026-06");
        Console.WriteLine("  DMARCTracker config");
    }
}

internal sealed class AppConfig
{
    public string? OutputDirectory { get; set; }

    private static string ConfigDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DMARCTracker");

    private static string ConfigPath => Path.Combine(ConfigDirectory, "config.json");

    public static AppConfig Load()
    {
        if (!File.Exists(ConfigPath)) return new AppConfig();
        var json = File.ReadAllText(ConfigPath);
        return JsonSerializer.Deserialize<AppConfig>(json) ?? new AppConfig();
    }

    public void Save()
    {
        Directory.CreateDirectory(ConfigDirectory);
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(ConfigPath, json);
    }
}

internal sealed class TemporaryExtraction : IDisposable
{
    public string XmlPath { get; }
    private readonly string? _directoryToDelete;

    public TemporaryExtraction(string xmlPath, string? directoryToDelete)
    {
        XmlPath = xmlPath;
        _directoryToDelete = directoryToDelete;
    }

    public void Dispose()
    {
        if (!string.IsNullOrWhiteSpace(_directoryToDelete) && Directory.Exists(_directoryToDelete))
        {
            try { Directory.Delete(_directoryToDelete, recursive: true); }
            catch { /* best effort cleanup */ }
        }
    }
}

internal static class ReportExtractor
{
    public static TemporaryExtraction ExtractXml(string reportPath)
    {
        var extension = Path.GetExtension(reportPath).ToLowerInvariant();

        if (extension == ".xml")
        {
            return new TemporaryExtraction(reportPath, null);
        }

        var tempDirectory = Path.Combine(Path.GetTempPath(), "DMARCTracker", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);

        if (extension == ".gz")
        {
            var outputFile = Path.Combine(tempDirectory, Path.GetFileNameWithoutExtension(reportPath));
            if (!outputFile.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) outputFile += ".xml";

            using var source = File.OpenRead(reportPath);
            using var gzip = new GZipStream(source, CompressionMode.Decompress);
            using var destination = File.Create(outputFile);
            gzip.CopyTo(destination);

            return new TemporaryExtraction(outputFile, tempDirectory);
        }

        if (extension == ".zip")
        {
            ZipFile.ExtractToDirectory(reportPath, tempDirectory);
            var xmlFile = Directory.GetFiles(tempDirectory, "*.xml", SearchOption.AllDirectories).FirstOrDefault();
            if (xmlFile is null) throw new InvalidOperationException("No XML file was found in the ZIP archive.");
            return new TemporaryExtraction(xmlFile, tempDirectory);
        }

        throw new InvalidOperationException("Unsupported report file type. Expected .xml, .gz, or .zip.");
    }
}

internal sealed class DmarcReport
{
    public string ReportId { get; init; } = string.Empty;
    public string ReportingOrg { get; init; } = string.Empty;
    public DateTime ReportBegin { get; init; }
    public DateTime ReportEnd { get; init; }
    public List<DmarcRecord> Records { get; init; } = [];
}

internal sealed class DmarcRecord
{
    public string SourceIp { get; init; } = string.Empty;
    public int Count { get; init; }
    public string SpfResult { get; init; } = string.Empty;
    public string DkimResult { get; init; } = string.Empty;
    public string Disposition { get; init; } = string.Empty;
    public bool DmarcPassed => SpfResult.Equals("pass", StringComparison.OrdinalIgnoreCase) || DkimResult.Equals("pass", StringComparison.OrdinalIgnoreCase);
}

internal static class DmarcParser
{
    public static DmarcReport Parse(string xmlPath)
    {
        var document = XDocument.Load(xmlPath);
        var root = document.Root ?? throw new InvalidOperationException("Invalid DMARC XML report.");

        var metadata = root.ElementByLocalName("report_metadata") ?? throw new InvalidOperationException("Missing report_metadata.");
        var dateRange = metadata.ElementByLocalName("date_range") ?? throw new InvalidOperationException("Missing date_range.");

        var beginUnix = long.Parse(dateRange.ElementValue("begin"), CultureInfo.InvariantCulture);
        var endUnix = long.Parse(dateRange.ElementValue("end"), CultureInfo.InvariantCulture);

        var records = root.ElementsByLocalName("record")
            .Select(record =>
            {
                var row = record.ElementByLocalName("row") ?? throw new InvalidOperationException("Record missing row.");
                var policy = row.ElementByLocalName("policy_evaluated") ?? throw new InvalidOperationException("Record missing policy_evaluated.");

                return new DmarcRecord
                {
                    SourceIp = row.ElementValue("source_ip"),
                    Count = int.Parse(row.ElementValue("count"), CultureInfo.InvariantCulture),
                    SpfResult = policy.ElementValue("spf"),
                    DkimResult = policy.ElementValue("dkim"),
                    Disposition = policy.ElementValue("disposition")
                };
            })
            .Where(r => !string.IsNullOrWhiteSpace(r.SourceIp))
            .ToList();

        return new DmarcReport
        {
            ReportId = metadata.ElementValue("report_id"),
            ReportingOrg = metadata.ElementValue("org_name"),
            ReportBegin = DateTimeOffset.FromUnixTimeSeconds(beginUnix).UtcDateTime.Date,
            ReportEnd = DateTimeOffset.FromUnixTimeSeconds(endUnix).UtcDateTime.Date,
            Records = records
        };
    }
}

internal static class XmlExtensions
{
    public static XElement? ElementByLocalName(this XContainer element, string localName) =>
        element.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));

    public static IEnumerable<XElement> ElementsByLocalName(this XContainer element, string localName) =>
        element.Elements().Where(e => e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));

    public static string ElementValue(this XContainer element, string localName) =>
        element.ElementByLocalName(localName)?.Value.Trim() ?? string.Empty;
}

internal interface ICounterAggregate
{
    DateTime FirstSeen { get; set; }
    DateTime LastSeen { get; set; }
    DateTime? LastFailureSeen { get; set; }
    int TotalMessageCount { get; set; }
    int ReportCount { get; set; }
    int PassingMessageCount { get; set; }
    int FailingMessageCount { get; set; }
    string LastSpfResult { get; set; }
    string LastDkimResult { get; set; }
    string LastDisposition { get; set; }
    string LastReportingOrg { get; set; }
}

internal sealed class SenderAggregate : ICounterAggregate
{
    public string SourceIp { get; set; } = string.Empty;
    public string SourceHostname { get; set; } = string.Empty;
    public string SourceProvider { get; set; } = string.Empty;
    public string ApprovedService { get; set; } = string.Empty;
    public string ReviewStatus { get; set; } = "pending";
    public DateTime FirstSeen { get; set; }
    public DateTime LastSeen { get; set; }
    public DateTime? LastFailureSeen { get; set; }
    public int TotalMessageCount { get; set; }
    public int ReportCount { get; set; }
    public int PassingMessageCount { get; set; }
    public int FailingMessageCount { get; set; }
    public string LastSpfResult { get; set; } = string.Empty;
    public string LastDkimResult { get; set; } = string.Empty;
    public string LastDisposition { get; set; } = string.Empty;
    public string LastReportingOrg { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
}

internal sealed class MonthlyActivity : ICounterAggregate
{
    public string YearMonth { get; set; } = string.Empty;
    public string SourceIp { get; set; } = string.Empty;
    public DateTime FirstSeen { get; set; }
    public DateTime LastSeen { get; set; }
    public DateTime? LastFailureSeen { get; set; }
    public int TotalMessageCount { get; set; }
    public int ReportCount { get; set; }
    public int PassingMessageCount { get; set; }
    public int FailingMessageCount { get; set; }
    public string LastSpfResult { get; set; } = string.Empty;
    public string LastDkimResult { get; set; } = string.Empty;
    public string LastDisposition { get; set; } = string.Empty;
    public string LastReportingOrg { get; set; } = string.Empty;

    public string Key => CreateKey(YearMonth, SourceIp);
    public static string CreateKey(string yearMonth, string sourceIp) => $"{yearMonth}|{sourceIp}";
}

internal static class SenderRegistryCsv
{
    private static readonly string[] Headers =
    [
        "source_ip",
        "source_hostname",
        "source_provider",
        "approved_service",
        "review_status",
        "first_seen",
        "last_seen",
        "last_failure_seen",
        "total_message_count",
        "report_count",
        "passing_message_count",
        "failing_message_count",
        "last_spf_result",
        "last_dkim_result",
        "last_disposition",
        "last_reporting_org",
        "notes"
    ];

    public static List<SenderAggregate> Read(string path)
    {
        if (!File.Exists(path)) return [];
        var lines = File.ReadAllLines(path);
        if (lines.Length <= 1) return [];

        return lines.Skip(1)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(ParseRow)
            .ToList();
    }

    public static void Write(string path, IEnumerable<SenderAggregate> rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        using var writer = new StreamWriter(path, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        writer.WriteLine(string.Join(',', Headers));

        foreach (var row in rows)
        {
            writer.WriteLine(string.Join(',',
                Csv.Escape(row.SourceIp),
                Csv.Escape(row.SourceHostname),
                Csv.Escape(row.SourceProvider),
                Csv.Escape(row.ApprovedService),
                Csv.Escape(row.ReviewStatus),
                Csv.Escape(Csv.ToDate(row.FirstSeen)),
                Csv.Escape(Csv.ToDate(row.LastSeen)),
                Csv.Escape(row.LastFailureSeen.HasValue ? Csv.ToDate(row.LastFailureSeen.Value) : string.Empty),
                row.TotalMessageCount.ToString(CultureInfo.InvariantCulture),
                row.ReportCount.ToString(CultureInfo.InvariantCulture),
                row.PassingMessageCount.ToString(CultureInfo.InvariantCulture),
                row.FailingMessageCount.ToString(CultureInfo.InvariantCulture),
                Csv.Escape(row.LastSpfResult),
                Csv.Escape(row.LastDkimResult),
                Csv.Escape(row.LastDisposition),
                Csv.Escape(row.LastReportingOrg),
                Csv.Escape(row.Notes)
            ));
        }
    }

    private static SenderAggregate ParseRow(string line)
    {
        var fields = Csv.Split(line);
        string Field(int i) => i < fields.Count ? fields[i] : string.Empty;

        return new SenderAggregate
        {
            SourceIp = Field(0),
            SourceHostname = Field(1),
            SourceProvider = Field(2),
            ApprovedService = Field(3),
            ReviewStatus = string.IsNullOrWhiteSpace(Field(4)) ? "pending" : Field(4),
            FirstSeen = Csv.ParseDate(Field(5)),
            LastSeen = Csv.ParseDate(Field(6)),
            LastFailureSeen = string.IsNullOrWhiteSpace(Field(7)) ? null : Csv.ParseDate(Field(7)),
            TotalMessageCount = Csv.ParseInt(Field(8)),
            ReportCount = Csv.ParseInt(Field(9)),
            PassingMessageCount = Csv.ParseInt(Field(10)),
            FailingMessageCount = Csv.ParseInt(Field(11)),
            LastSpfResult = Field(12),
            LastDkimResult = Field(13),
            LastDisposition = Field(14),
            LastReportingOrg = Field(15),
            Notes = Field(16)
        };
    }
}

internal static class MonthlyActivityCsv
{
    private static readonly string[] Headers =
    [
        "year_month",
        "source_ip",
        "first_seen",
        "last_seen",
        "last_failure_seen",
        "total_message_count",
        "report_count",
        "passing_message_count",
        "failing_message_count",
        "last_spf_result",
        "last_dkim_result",
        "last_disposition",
        "last_reporting_org"
    ];

    public static List<MonthlyActivity> Read(string path)
    {
        if (!File.Exists(path)) return [];
        var lines = File.ReadAllLines(path);
        if (lines.Length <= 1) return [];

        return lines.Skip(1)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(ParseRow)
            .ToList();
    }

    public static void Write(string path, IEnumerable<MonthlyActivity> rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        using var writer = new StreamWriter(path, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        writer.WriteLine(string.Join(',', Headers));

        foreach (var row in rows)
        {
            writer.WriteLine(string.Join(',',
                Csv.Escape(row.YearMonth),
                Csv.Escape(row.SourceIp),
                Csv.Escape(Csv.ToDate(row.FirstSeen)),
                Csv.Escape(Csv.ToDate(row.LastSeen)),
                Csv.Escape(row.LastFailureSeen.HasValue ? Csv.ToDate(row.LastFailureSeen.Value) : string.Empty),
                row.TotalMessageCount.ToString(CultureInfo.InvariantCulture),
                row.ReportCount.ToString(CultureInfo.InvariantCulture),
                row.PassingMessageCount.ToString(CultureInfo.InvariantCulture),
                row.FailingMessageCount.ToString(CultureInfo.InvariantCulture),
                Csv.Escape(row.LastSpfResult),
                Csv.Escape(row.LastDkimResult),
                Csv.Escape(row.LastDisposition),
                Csv.Escape(row.LastReportingOrg)
            ));
        }
    }

    private static MonthlyActivity ParseRow(string line)
    {
        var fields = Csv.Split(line);
        string Field(int i) => i < fields.Count ? fields[i] : string.Empty;

        return new MonthlyActivity
        {
            YearMonth = Field(0),
            SourceIp = Field(1),
            FirstSeen = Csv.ParseDate(Field(2)),
            LastSeen = Csv.ParseDate(Field(3)),
            LastFailureSeen = string.IsNullOrWhiteSpace(Field(4)) ? null : Csv.ParseDate(Field(4)),
            TotalMessageCount = Csv.ParseInt(Field(5)),
            ReportCount = Csv.ParseInt(Field(6)),
            PassingMessageCount = Csv.ParseInt(Field(7)),
            FailingMessageCount = Csv.ParseInt(Field(8)),
            LastSpfResult = Field(9),
            LastDkimResult = Field(10),
            LastDisposition = Field(11),
            LastReportingOrg = Field(12)
        };
    }
}

internal static class MonthlyComplianceCsv
{
    private static readonly string[] Headers =
    [
        "year_month",
        "source_ip",
        "source_hostname",
        "source_provider",
        "approved_service",
        "review_status",
        "first_seen_in_month",
        "last_seen_in_month",
        "last_failure_seen_in_month",
        "total_message_count",
        "report_count",
        "passing_message_count",
        "failing_message_count",
        "last_spf_result",
        "last_dkim_result",
        "last_disposition",
        "last_reporting_org",
        "notes"
    ];

    public static void Write(string path, IEnumerable<MonthlyActivity> activities, IReadOnlyDictionary<string, SenderAggregate> senders)
    {
        using var writer = new StreamWriter(path, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        writer.WriteLine(string.Join(',', Headers));

        foreach (var activity in activities)
        {
            senders.TryGetValue(activity.SourceIp, out var sender);

            writer.WriteLine(string.Join(',',
                Csv.Escape(activity.YearMonth),
                Csv.Escape(activity.SourceIp),
                Csv.Escape(sender?.SourceHostname ?? string.Empty),
                Csv.Escape(sender?.SourceProvider ?? string.Empty),
                Csv.Escape(sender?.ApprovedService ?? string.Empty),
                Csv.Escape(sender?.ReviewStatus ?? "pending"),
                Csv.Escape(Csv.ToDate(activity.FirstSeen)),
                Csv.Escape(Csv.ToDate(activity.LastSeen)),
                Csv.Escape(activity.LastFailureSeen.HasValue ? Csv.ToDate(activity.LastFailureSeen.Value) : string.Empty),
                activity.TotalMessageCount.ToString(CultureInfo.InvariantCulture),
                activity.ReportCount.ToString(CultureInfo.InvariantCulture),
                activity.PassingMessageCount.ToString(CultureInfo.InvariantCulture),
                activity.FailingMessageCount.ToString(CultureInfo.InvariantCulture),
                Csv.Escape(activity.LastSpfResult),
                Csv.Escape(activity.LastDkimResult),
                Csv.Escape(activity.LastDisposition),
                Csv.Escape(activity.LastReportingOrg),
                Csv.Escape(sender?.Notes ?? string.Empty)
            ));
        }
    }
}

internal static class Csv
{
    public static string ToDate(DateTime value) => value == default ? string.Empty : value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static DateTime ParseDate(string value) =>
        DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date.Date
            : default;

    public static int ParseInt(string value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) ? result : 0;

    public static string Escape(string value)
    {
        value ??= string.Empty;
        if (!value.Contains(',') && !value.Contains('"') && !value.Contains('\n') && !value.Contains('\r')) return value;
        return $"\"{value.Replace("\"", "\"\"")}\"";
    }

    public static List<string> Split(string line)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (c == ',' && !inQuotes)
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        result.Add(current.ToString());
        return result;
    }
}

internal static class DnsLookup
{
    public static async Task<string> ResolveAsync(string ipAddress)
    {
        try
        {
            var entry = await Dns.GetHostEntryAsync(ipAddress);
            return entry.HostName ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}

internal static class ProviderGuess
{
    public static string Guess(string hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname)) return string.Empty;
        var h = hostname.ToLowerInvariant();

        if (h.Contains("google") || h.Contains("1e100.net")) return "Google";
        if (h.Contains("outlook") || h.Contains("protection.outlook") || h.Contains("microsoft")) return "Microsoft";
        if (h.Contains("mailgun")) return "Mailgun";
        if (h.Contains("sendgrid")) return "SendGrid";
        if (h.Contains("amazonses") || h.Contains("amazonaws")) return "Amazon SES";
        if (h.Contains("knowbe4")) return "KnowBe4";
        if (h.Contains("pipedrive")) return "Pipedrive";
        if (h.Contains("salesforce")) return "Salesforce";
        if (h.Contains("hubspot")) return "HubSpot";
        if (h.Contains("mailchimp") || h.Contains("mandrill")) return "Mailchimp/Mandrill";
        if (h.Contains("postmark")) return "Postmark";
        if (h.Contains("sparkpost")) return "SparkPost";

        return string.Empty;
    }
}
