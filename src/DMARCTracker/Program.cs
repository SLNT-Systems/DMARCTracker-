using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;

namespace DMARCTracker;

internal static class Program
{
    private static readonly string[] ValidStatuses = ["pending", "approved", "blocked", "watch", "ignored"];
  

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        AppConfig? config = null;
        AppLogger? logger = null;

        try
        {
            config = AppConfig.Load();
            config.OutputDirectory = PromptForValidOutputDirectory(config.OutputDirectory);
            config.Save();

            logger = new AppLogger(config.OutputDirectory);
            Database.Initialize(config.DatabasePath);

            if (args.Length == 0)
            {
                args = PromptForCommandArgs();
            }

            if (File.Exists(args[0]))
            {
                await ProcessReportAsync(args[0], config, logger);
                return 0;
            }

            var command = args[0].Trim().ToLowerInvariant();

            switch (command)
            {
                case "p":
                case "process":
                    var path = args.Length >= 2 ? args[1] : PromptRequired("DMARC report path (.xml, .gz, .zip): ");
                    await ProcessReportAsync(path, config, logger);
                    return 0;

                case "pf":
                case "process-folder":
                    var pf_path = args.Length >= 2 ? args[1] : PromptRequired("DMARC report folder path: ");
                    await ProcessFolderAsync(pf_path, config, logger);
                    return 0;

                case "r":
                case "review":
                    var status = args.Length >= 2 ? args[1] : PromptStatus("Review which provider status? ");
                    ReviewProviders(config, status);
                    return 0;

                case "m":
                case "month":
                case "monthly":
                case "report":
                    var month = args.Length >= 2 ? args[1] : PromptRequired("Month to report (yyyy-MM): ");
                    GenerateMonthlyComplianceReport(config, month);
                    return 0;

                case "i":
                case "import":
                case "import-csv":
                    var importPath = args.Length >= 2 ? args[1] : PromptRequired("Sender CSV export path: ");
                    ImportSenderCsv(config, importPath);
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
            logger?.Error("Unhandled application error.", ex);
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static async Task ProcessFolderAsync (string folderPath, AppConfig config, AppLogger logger)
    {
        var allowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".gz",
            ".zip",
            ".xml"
        };

        try 
        {
        
            var filePaths = Directory.EnumerateFiles(folderPath, "*.*", SearchOption.TopDirectoryOnly)
                                    .Where(file => allowedExtensions.Contains(Path.GetExtension(file)));
    
            Console.WriteLine($"Processing DMARC report file(s) in  {folderPath}.");

            var processed = 0;
            var failed = 0;

            
            foreach (var filePath in filePaths)
            {
                Console.WriteLine();
                Console.WriteLine($"-- Processing '{filePath}'");

                try
                {
                    await ProcessReportAsync(filePath, config, logger);
                    processed++;
                } 
                catch (Exception ex)
                {
                    failed++;
                    logger.Error($"Failed to process report file '{filePath}'.", ex);
                    Console.Error.WriteLine($"Failed: {Path.GetFileName(filePath)}");
                    Console.Error.WriteLine($"Reason: {ex.Message}");
                }
            }

            if (processed==0 && failed ==0)
            {
                Console.WriteLine($"No DMARC report files found in: {folderPath}");
                return;
            }             

            Console.WriteLine();
            Console.WriteLine($"Folder processing complete. Processed: {processed}. Failed: {failed}.");
            
        }
        catch (UnauthorizedAccessException)
        {
            Console.WriteLine("Access denied to one or more folders.");
        }
        catch (DirectoryNotFoundException)
        {
            Console.WriteLine("The specified directory was not found.");
        }
            
        
        
    }

    private static async Task ProcessReportAsync(string reportPath, AppConfig config, AppLogger logger)
    {
        if (!File.Exists(reportPath))
        {
            throw new FileNotFoundException("The DMARC report file was not found.", reportPath);
        }

        DmarcReport report;
        string fileName = Path.GetFileName(reportPath);
        string fileHash = FileHash.Sha256(reportPath);

        try
        {
            using var extracted = ReportExtractor.ExtractXml(reportPath);
            report = DmarcParser.Parse(extracted.XmlPath);
        }
        catch (Exception ex)
        {
            logger.Error($"Failed to extract or parse DMARC report. File='{fileName}', Hash='{fileHash}'.", ex);
            throw;
        }

        using var connection = Database.Open(config.DatabasePath);
        using var transaction = connection.BeginTransaction( System.Data.IsolationLevel.Serializable);         

        var existingReport = ProcessedReportRepository.FindByReportId(connection, transaction, report.ReportId);
        if (existingReport is not null)
        {
            ProcessedReportRepository.Insert(connection, transaction, new ProcessedReportRow
            {
                ReportId = report.ReportId,
                ReportingOrg = report.ReportingOrg,
                ReportingEmail = report.ReportingEmail,
                SourceFileName = fileName,
                SourceFileHash = fileHash,
                SourceHint = config.SourceHint ?? string.Empty,
                BeginDate = report.ReportBegin,
                EndDate = report.ReportEnd,
                ProcessingStatus = "duplicate",
                ErrorMessage = $"Duplicate of processed_report_id={existingReport.Value}"
            });

            transaction.Commit();
            Console.WriteLine($"Duplicate report skipped: {report.ReportId}");
            return;
        }

        var processedReportId = ProcessedReportRepository.Insert(connection, transaction, new ProcessedReportRow
        {
            ReportId = report.ReportId,
            ReportingOrg = report.ReportingOrg,
            ReportingEmail = report.ReportingEmail,
            SourceFileName = fileName,
            SourceFileHash = fileHash,
            SourceHint = config.SourceHint ?? string.Empty,
            BeginDate = report.ReportBegin,
            EndDate = report.ReportEnd,
            ProcessingStatus = "processed",
            ErrorMessage = string.Empty
        });

        var newProviderCount = 0;
        var newDomainCount = 0;
        var newHostCount = 0;
        var newIpCount = 0;
        var failureRows = 0;
        var reportMonth = report.ReportBegin.ToString("yyyy-MM", CultureInfo.InvariantCulture);

        foreach (var record in report.Records)
        {
            var hostname = await DnsLookup.ResolveAsync(record.SourceIp);
            var providerDomainName = DomainNormalizer.GetProviderDomain(hostname);
            var guessedProviderName = ProviderGuess.Guess(hostname, providerDomainName);

            var providerDomain = ProviderDomainRepository.FindByDomain(connection, transaction, providerDomainName);
            long providerId;
            long providerDomainId;

            if (providerDomain is not null)
            {
                providerDomainId = providerDomain.Value.Id;
                providerId = providerDomain.Value.ProviderId;
                ProviderRepository.Touch(connection, transaction, providerId, report.ReportBegin, report.ReportEnd);
                ProviderDomainRepository.Touch(connection, transaction, providerDomainId, report.ReportBegin, report.ReportEnd);
            }
            else
            {
                providerId = ProviderRepository.FindByName(connection, transaction, guessedProviderName)
                    ?? ProviderRepository.Insert(connection, transaction, new ProviderRow
                    {
                        Name = guessedProviderName,
                        ReviewStatus = "pending",
                        ApprovedService = string.Empty,
                        Notes = string.Empty,
                        FirstSeen = report.ReportBegin,
                        LastSeen = report.ReportEnd
                    });

                if (!ProviderRepository.ExistedInCurrentRun(connection, transaction, providerId, report.ReportBegin, report.ReportEnd))
                {
                    newProviderCount++;
                }

                providerDomainId = ProviderDomainRepository.Insert(connection, transaction, new ProviderDomainRow
                {
                    ProviderId = providerId,
                    Domain = providerDomainName,
                    FirstSeen = report.ReportBegin,
                    LastSeen = report.ReportEnd
                });
                newDomainCount++;
            }

            var senderHost = SenderHostRepository.FindByHostname(connection, transaction, hostname);
            long senderHostId;
            if (senderHost is null)
            {
                senderHostId = SenderHostRepository.Insert(connection, transaction, new SenderHostRow
                {
                    ProviderDomainId = providerDomainId,
                    Hostname = hostname,
                    FirstSeen = report.ReportBegin,
                    LastSeen = report.ReportEnd
                });
                newHostCount++;
            }
            else
            {
                senderHostId = senderHost.Value.Id;
                SenderHostRepository.Touch(connection, transaction, senderHostId, report.ReportBegin, report.ReportEnd);
            }

            var senderIp = SenderIpRepository.FindByIp(connection, transaction, record.SourceIp);
            long senderIpId;
            if (senderIp is null)
            {
                senderIpId = SenderIpRepository.Insert(connection, transaction, new SenderIpRow
                {
                    SenderHostId = senderHostId,
                    IpAddress = record.SourceIp,
                    FirstSeen = report.ReportBegin,
                    LastSeen = report.ReportEnd
                });
                newIpCount++;
            }
            else
            {
                senderIpId = senderIp.Value.Id;
            }

            SenderIpRepository.UpdateCounters(connection, transaction, senderIpId, report, record);
            MonthlyActivityRepository.Upsert(connection, transaction, reportMonth, providerId, providerDomainId, senderHostId, senderIpId, report, record);

            if (!record.DmarcPassed)
            {
                DmarcFailureRepository.Insert(connection, transaction, new DmarcFailureRow
                {
                    ProcessedReportId = processedReportId,
                    ProviderId = providerId,
                    ProviderDomainId = providerDomainId,
                    SenderHostId = senderHostId,
                    SenderIpId = senderIpId,
                    SourceIp = record.SourceIp,
                    Hostname = hostname,
                    HeaderFrom = record.HeaderFrom,
                    SpfDomain = record.SpfDomain,
                    SpfResult = record.SpfResult,
                    DkimDomain = record.DkimDomain,
                    DkimResult = record.DkimResult,
                    DmarcSpfResult = record.PolicySpfResult,
                    DmarcDkimResult = record.PolicyDkimResult,
                    Disposition = record.Disposition,
                    MessageCount = record.Count,
                    ReportBeginDate = report.ReportBegin,
                    ReportEndDate = report.ReportEnd,
                    ReportingOrg = report.ReportingOrg
                });
                failureRows++;
            }
        }

        transaction.Commit();

        Console.WriteLine($"Processed: {fileName}");
        Console.WriteLine($"Report ID: {report.ReportId}");
        Console.WriteLine($"Report window: {report.ReportBegin:yyyy-MM-dd} to {report.ReportEnd:yyyy-MM-dd}");
        Console.WriteLine($"Records processed: {report.Records.Count}");
        Console.WriteLine($"New providers/domains/hosts/IPs: {newProviderCount}/{newDomainCount}/{newHostCount}/{newIpCount}");
        Console.WriteLine($"DMARC authentication failure rows: {failureRows}");
        Console.WriteLine($"Database: {config.DatabasePath}");
    }

    private static void ImportSenderCsv(AppConfig config, string csvPath)
    {
        if (!File.Exists(csvPath))
        {
            throw new FileNotFoundException("The sender CSV file was not found.", csvPath);
        }

        using var connection = Database.Open(config.DatabasePath);
        using var transaction = connection.BeginTransaction();

        var imported = 0;
        var skipped = 0;
        var createdProviders = 0;
        var createdDomains = 0;
        var createdHosts = 0;
        var createdIps = 0;

        using var reader = new StreamReader(csvPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var headerLine = reader.ReadLine();
        if (string.IsNullOrWhiteSpace(headerLine))
        {
            throw new InvalidOperationException("The CSV file is empty.");
        }

        var headers = Csv.ParseLine(headerLine)
            .Select((name, index) => new { Name = name.Trim().ToLowerInvariant(), Index = index })
            .GroupBy(x => x.Name)
            .ToDictionary(g => g.Key, g => g.First().Index, StringComparer.OrdinalIgnoreCase);

        string? line;
        var lineNumber = 1;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line)) continue;

            var values = Csv.ParseLine(line);
            var sourceIp = Csv.Get(values, headers, "source_ip", "ip_address").Trim();
            if (string.IsNullOrWhiteSpace(sourceIp))
            {
                skipped++;
                continue;
            }

            var hostname = Csv.Get(values, headers, "source_hostname", "hostname").Trim().TrimEnd('.').ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(hostname)) hostname = $"unknown-{sourceIp}";

            var providerDomainName = Csv.Get(values, headers, "provider_domain", "root_domain").Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(providerDomainName)) providerDomainName = DomainNormalizer.GetProviderDomain(hostname);

            var providerName = Csv.Get(values, headers, "source_provider", "provider", "provider_name").Trim();
            if (string.IsNullOrWhiteSpace(providerName)) providerName = ProviderGuess.Guess(hostname, providerDomainName);

            var reviewStatus = Csv.Get(values, headers, "review_status").Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(reviewStatus)) reviewStatus = "pending";
            if (!ValidStatuses.Contains(reviewStatus)) reviewStatus = "pending";

            var approvedService = Csv.Get(values, headers, "approved_service").Trim();
            var notes = Csv.Get(values, headers, "notes").Trim();
            var firstSeen = Csv.GetDate(values, headers, DateTime.UtcNow.Date, "first_seen", "first_seen_in_month");
            var lastSeen = Csv.GetDate(values, headers, firstSeen, "last_seen", "last_seen_in_month");
            if (lastSeen < firstSeen) lastSeen = firstSeen;
            var lastFailureSeen = Csv.GetNullableDate(values, headers, "last_failure_seen", "last_failure_seen_in_month");

            var totalMessages = Csv.GetLong(values, headers, "total_message_count");
            var reportCount = Csv.GetLong(values, headers, "report_count");
            var passingMessages = Csv.GetLong(values, headers, "passing_message_count");
            var failingMessages = Csv.GetLong(values, headers, "failing_message_count");
            var lastSpfResult = Csv.Get(values, headers, "last_spf_result").Trim();
            var lastDkimResult = Csv.Get(values, headers, "last_dkim_result").Trim();
            var lastDisposition = Csv.Get(values, headers, "last_disposition").Trim();
            var lastReportingOrg = Csv.Get(values, headers, "last_reporting_org").Trim();

            var existingProviderId = ProviderRepository.FindByName(connection, transaction, providerName);
            var providerId = existingProviderId ?? ProviderRepository.Insert(connection, transaction, new ProviderRow
            {
                Name = providerName,
                ReviewStatus = reviewStatus,
                ApprovedService = approvedService,
                Notes = notes,
                FirstSeen = firstSeen,
                LastSeen = lastSeen
            });
            if (existingProviderId is null) createdProviders++;
            ProviderRepository.MergeImportedReview(connection, transaction, providerId, reviewStatus, approvedService, notes, firstSeen, lastSeen);

            var existingDomain = ProviderDomainRepository.FindByDomain(connection, transaction, providerDomainName);
            long providerDomainId;
            if (existingDomain is null)
            {
                providerDomainId = ProviderDomainRepository.Insert(connection, transaction, new ProviderDomainRow
                {
                    ProviderId = providerId,
                    Domain = providerDomainName,
                    FirstSeen = firstSeen,
                    LastSeen = lastSeen
                });
                createdDomains++;
            }
            else
            {
                providerDomainId = existingDomain.Value.Id;
                ProviderDomainRepository.Touch(connection, transaction, providerDomainId, firstSeen, lastSeen);
            }

            var existingHost = SenderHostRepository.FindByHostname(connection, transaction, hostname);
            long senderHostId;
            if (existingHost is null)
            {
                senderHostId = SenderHostRepository.Insert(connection, transaction, new SenderHostRow
                {
                    ProviderDomainId = providerDomainId,
                    Hostname = hostname,
                    FirstSeen = firstSeen,
                    LastSeen = lastSeen
                });
                createdHosts++;
            }
            else
            {
                senderHostId = existingHost.Value.Id;
                SenderHostRepository.Touch(connection, transaction, senderHostId, firstSeen, lastSeen);
            }

            var existingIp = SenderIpRepository.FindByIp(connection, transaction, sourceIp);
            long senderIpId;
            if (existingIp is null)
            {
                senderIpId = SenderIpRepository.Insert(connection, transaction, new SenderIpRow
                {
                    SenderHostId = senderHostId,
                    IpAddress = sourceIp,
                    FirstSeen = firstSeen,
                    LastSeen = lastSeen
                });
                createdIps++;
            }
            else
            {
                senderIpId = existingIp.Value.Id;
            }

            SenderIpRepository.MergeImportedCounters(
                connection,
                transaction,
                senderIpId,
                firstSeen,
                lastSeen,
                lastFailureSeen,
                totalMessages,
                reportCount,
                passingMessages,
                failingMessages,
                lastSpfResult,
                lastDkimResult,
                lastDisposition,
                lastReportingOrg);

            imported++;
        }

        transaction.Commit();

        Console.WriteLine($"Imported sender CSV: {csvPath}");
        Console.WriteLine($"Rows imported/skipped: {imported}/{skipped}");
        Console.WriteLine($"New providers/domains/hosts/IPs: {createdProviders}/{createdDomains}/{createdHosts}/{createdIps}");
        Console.WriteLine($"Database: {config.DatabasePath}");
    }

    private static void ReviewProviders(AppConfig config, string status)
    {
        status = NormalizeStatus(status);
        using var connection = Database.Open(config.DatabasePath);

        var providers = ProviderRepository.ListByStatus(connection, status);
        if (providers.Count == 0)
        {
            Console.WriteLine($"No providers found with status '{status}'.");
            return;
        }

        var updated = 0;
        foreach (var provider in providers)
        {
            var domains = ProviderDomainRepository.ListForProvider(connection, provider.Id);
            var summary = ProviderRepository.GetSummary(connection, provider.Id);

            Console.WriteLine();
            Console.WriteLine($"Provider: {provider.Name}");
            Console.WriteLine($"Status: {provider.ReviewStatus}");
            Console.WriteLine($"Approved service: {provider.ApprovedService}");
            Console.WriteLine($"First/Last Seen: {provider.FirstSeen:yyyy-MM-dd} / {provider.LastSeen:yyyy-MM-dd}");
            Console.WriteLine($"Domains: {string.Join(", ", domains.Select(d => d.Domain))}");
            Console.WriteLine($"Messages: {summary.TotalMessages} | Passing: {summary.PassingMessages} | Failing: {summary.FailingMessages}");
            Console.WriteLine($"Hosts/IPs: {summary.HostCount}/{summary.IpCount}");
            if (!string.IsNullOrWhiteSpace(provider.Notes)) Console.WriteLine($"Notes: {provider.Notes}");

            Console.Write("Action [a=approved, b=blocked, w=watch, p=pending, i=ignored, s=skip, c=cancel]: ");
            var action = (Console.ReadLine() ?? string.Empty).Trim().ToLowerInvariant();

            if (action is "c" or "cancel" or "q" or "quit")
            {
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

            Console.Write("Approved service / reason (blank to keep current): ");
            var service = Console.ReadLine()?.Trim();

            Console.Write("Notes (blank to keep current): ");
            var notes = Console.ReadLine()?.Trim();

            ProviderRepository.UpdateReview(connection, provider.Id, newStatus, service, notes);
            updated++;
            Console.WriteLine($"Updated to {newStatus}.");
        }

        Console.WriteLine();
        Console.WriteLine($"Review complete. Updated providers: {updated}");
    }

    private static void GenerateMonthlyComplianceReport(AppConfig config, string month)
    {
        month = NormalizeMonth(month);
        using var connection = Database.Open(config.DatabasePath);

        var rows = MonthlyComplianceRepository.List(connection, month);
        if (rows.Count == 0)
        {
            Console.WriteLine($"No DMARC activity found for {month}.");
            return;
        }

        var reportDirectory = Path.Combine(config.OutputDirectory!, "reports");
        Directory.CreateDirectory(reportDirectory);
        var reportPath = Path.Combine(reportDirectory, $"{month}_compliance.csv");
        MonthlyComplianceCsv.Write(reportPath, rows);

        var pending = rows.Count(r => r.ReviewStatus == "pending");
        var failing = rows.Count(r => r.FailingMessageCount > 0);
        var totalMessages = rows.Sum(r => r.TotalMessageCount);

        Console.WriteLine($"Generated monthly compliance report: {reportPath}");
        Console.WriteLine($"Month: {month}");
        Console.WriteLine($"Sources seen: {rows.Count}");
        Console.WriteLine($"Messages seen: {totalMessages}");
        Console.WriteLine($"Pending providers: {pending}");
        Console.WriteLine($"Sources with failures: {failing}");
    }

    private static string PromptForValidOutputDirectory(string? current)
    {
        while (string.IsNullOrWhiteSpace(current) || !Directory.Exists(current))
        {
            if (!string.IsNullOrWhiteSpace(current))
            {
                Console.WriteLine($"Saved data directory does not exist: {current}");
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
        Console.WriteLine($"Current data directory: {config.OutputDirectory}");
        config.OutputDirectory = PromptForValidOutputDirectory(null);
        config.Save();
        Directory.CreateDirectory(Path.Combine(config.OutputDirectory!, "logs"));
        Directory.CreateDirectory(Path.Combine(config.OutputDirectory!, "reports"));
        Database.Initialize(config.DatabasePath);
        Console.WriteLine($"Saved data directory: {config.OutputDirectory}");
    }

    private static string[] PromptForCommandArgs()
    {
        Console.WriteLine("What do you want to do?");
        Console.WriteLine("  process - process a DMARC report");
        Console.WriteLine("  process-filder - process all DMARC reports in a folder");
        Console.WriteLine("  review  - review providers by status");
        Console.WriteLine("  month   - generate a monthly compliance report");
        Console.WriteLine("  import  - import an older sender CSV export");
        Console.WriteLine("  config  - update data directory");
        Console.Write("Command: ");

        var command = (Console.ReadLine() ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(command)) return ["help"];

        if (command.Equals("process", StringComparison.OrdinalIgnoreCase) || command.Equals("p", StringComparison.OrdinalIgnoreCase))
        {
            return [command, PromptRequired("DMARC report path (.xml, .gz, .zip): ")];
        }

        if (command.Equals("process-folder", StringComparison.OrdinalIgnoreCase) || command.Equals("pf", StringComparison.OrdinalIgnoreCase))
        {
            return [command, PromptRequired("DMARC report path: ")];
        }

        if (command.Equals("review", StringComparison.OrdinalIgnoreCase) || command.Equals("r", StringComparison.OrdinalIgnoreCase))
        {
            return [command, PromptStatus("Review which provider status? ")];
        }

        if (command.Equals("month", StringComparison.OrdinalIgnoreCase) || command.Equals("monthly", StringComparison.OrdinalIgnoreCase) || command.Equals("m", StringComparison.OrdinalIgnoreCase) || command.Equals("report", StringComparison.OrdinalIgnoreCase))
        {
            return [command, PromptRequired("Month to report (yyyy-MM): ")];
        }

        if (command.Equals("import", StringComparison.OrdinalIgnoreCase) || command.Equals("import-csv", StringComparison.OrdinalIgnoreCase) || command.Equals("i", StringComparison.OrdinalIgnoreCase))
        {
            return [command, PromptRequired("Sender CSV export path: ")];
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

    private static void PrintHelp()
    {
        Console.WriteLine("DMARCTracker");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  DMARCTracker process <report.xml|report.gz|report.zip>");
        Console.WriteLine("  DMARCTracker p <report.xml|report.gz|report.zip>");
        Console.WriteLine("  DMARCTracker process-flle <path/to/report>");
        Console.WriteLine("  DMARCTracker pf <path/to/report>");
        Console.WriteLine("  DMARCTracker <report.xml|report.gz|report.zip>");
        Console.WriteLine("  DMARCTracker review pending");
        Console.WriteLine("  DMARCTracker r pending");
        Console.WriteLine("  DMARCTracker month 2026-06");
        Console.WriteLine("  DMARCTracker m 2026-06");
        Console.WriteLine("  DMARCTracker import-csv <dmarc_senders.csv>");
        Console.WriteLine("  DMARCTracker i <dmarc_senders.csv>");
        Console.WriteLine("  DMARCTracker config");
    }
}

internal sealed class AppConfig
{
    public string? OutputDirectory { get; set; }
    public string? SourceHint { get; set; } = "Google Group / Gmail DMARC mailbox";
    public string DatabasePath => Path.Combine(OutputDirectory!, "dmarctracker.db");

    private static string ConfigDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DMARCTracker");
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

internal sealed class AppLogger
{
    private readonly string _logPath;

    public AppLogger(string outputDirectory)
    {
        var logDirectory = Path.Combine(outputDirectory, "logs");
        Directory.CreateDirectory(logDirectory);
        _logPath = Path.Combine(logDirectory, $"dmarctracker_{DateTime.Now:yyyy}.log");
    }

    public void Error(string message, Exception ex)
    {
        var entry = new StringBuilder();
        entry.AppendLine($"[{DateTimeOffset.Now:O}] ERROR {message}");
        entry.AppendLine(ex.ToString());
        entry.AppendLine();
        File.AppendAllText(_logPath, entry.ToString(), Encoding.UTF8);
    }
}

internal static class Database
{
    public static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = """
                                PRAGMA journal_mode = WAL;
                                PRAGMA busy_timeout = 10000;
                                PRAGMA foreign_keys = ON;
                                """;
        pragma.ExecuteNonQuery();
        return connection;
    }

    public static void Initialize(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        using var connection = Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = SchemaSql;
        command.ExecuteNonQuery();
    }

    private const string SchemaSql = """
CREATE TABLE IF NOT EXISTS providers (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT NOT NULL UNIQUE,
    review_status TEXT NOT NULL DEFAULT 'pending',
    approved_service TEXT NOT NULL DEFAULT '',
    notes TEXT NOT NULL DEFAULT '',
    first_seen TEXT NOT NULL,
    last_seen TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS provider_domains (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    provider_id INTEGER NOT NULL REFERENCES providers(id),
    domain TEXT NOT NULL UNIQUE,
    first_seen TEXT NOT NULL,
    last_seen TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS sender_hosts (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    provider_domain_id INTEGER NOT NULL REFERENCES provider_domains(id),
    hostname TEXT NOT NULL UNIQUE,
    first_seen TEXT NOT NULL,
    last_seen TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS sender_ips (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    sender_host_id INTEGER NOT NULL REFERENCES sender_hosts(id),
    ip_address TEXT NOT NULL UNIQUE,
    first_seen TEXT NOT NULL,
    last_seen TEXT NOT NULL,
    last_failure_seen TEXT NULL,
    total_message_count INTEGER NOT NULL DEFAULT 0,
    report_count INTEGER NOT NULL DEFAULT 0,
    passing_message_count INTEGER NOT NULL DEFAULT 0,
    failing_message_count INTEGER NOT NULL DEFAULT 0,
    last_spf_result TEXT NOT NULL DEFAULT '',
    last_dkim_result TEXT NOT NULL DEFAULT '',
    last_disposition TEXT NOT NULL DEFAULT '',
    last_reporting_org TEXT NOT NULL DEFAULT ''
);

CREATE TABLE IF NOT EXISTS monthly_activity (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    year_month TEXT NOT NULL,
    provider_id INTEGER NOT NULL REFERENCES providers(id),
    provider_domain_id INTEGER NOT NULL REFERENCES provider_domains(id),
    sender_host_id INTEGER NOT NULL REFERENCES sender_hosts(id),
    sender_ip_id INTEGER NOT NULL REFERENCES sender_ips(id),
    first_seen TEXT NOT NULL,
    last_seen TEXT NOT NULL,
    last_failure_seen TEXT NULL,
    total_message_count INTEGER NOT NULL DEFAULT 0,
    report_count INTEGER NOT NULL DEFAULT 0,
    passing_message_count INTEGER NOT NULL DEFAULT 0,
    failing_message_count INTEGER NOT NULL DEFAULT 0,
    last_spf_result TEXT NOT NULL DEFAULT '',
    last_dkim_result TEXT NOT NULL DEFAULT '',
    last_disposition TEXT NOT NULL DEFAULT '',
    last_reporting_org TEXT NOT NULL DEFAULT '',
    UNIQUE(year_month, sender_ip_id)
);

CREATE TABLE IF NOT EXISTS processed_reports (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    report_id TEXT NOT NULL,
    reporting_org TEXT NOT NULL DEFAULT '',
    reporting_email TEXT NOT NULL DEFAULT '',
    source_file_name TEXT NOT NULL DEFAULT '',
    source_file_hash TEXT NOT NULL DEFAULT '',
    source_hint TEXT NOT NULL DEFAULT '',
    begin_date TEXT NOT NULL,
    end_date TEXT NOT NULL,
    processed_at TEXT NOT NULL,
    processing_status TEXT NOT NULL,
    error_message TEXT NOT NULL DEFAULT ''
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_processed_reports_processed_report_id
ON processed_reports(report_id)
WHERE processing_status = 'processed';

CREATE TABLE IF NOT EXISTS dmarc_failures (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    processed_report_id INTEGER NOT NULL REFERENCES processed_reports(id),
    provider_id INTEGER NOT NULL REFERENCES providers(id),
    provider_domain_id INTEGER NOT NULL REFERENCES provider_domains(id),
    sender_host_id INTEGER NOT NULL REFERENCES sender_hosts(id),
    sender_ip_id INTEGER NOT NULL REFERENCES sender_ips(id),
    source_ip TEXT NOT NULL DEFAULT '',
    hostname TEXT NOT NULL DEFAULT '',
    header_from TEXT NOT NULL DEFAULT '',
    spf_domain TEXT NOT NULL DEFAULT '',
    spf_result TEXT NOT NULL DEFAULT '',
    dkim_domain TEXT NOT NULL DEFAULT '',
    dkim_result TEXT NOT NULL DEFAULT '',
    dmarc_spf_result TEXT NOT NULL DEFAULT '',
    dmarc_dkim_result TEXT NOT NULL DEFAULT '',
    disposition TEXT NOT NULL DEFAULT '',
    message_count INTEGER NOT NULL DEFAULT 0,
    report_begin_date TEXT NOT NULL,
    report_end_date TEXT NOT NULL,
    reporting_org TEXT NOT NULL DEFAULT '',
    created_at TEXT NOT NULL
);
""";
}

internal static class Db
{
    public static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        if (transaction is not null) command.Transaction = transaction;
        return command;
    }

    public static void Add(this SqliteCommand command, string name, object? value) => command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    public static string Date(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static DateTime ParseDate(string value) => DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date.Date : default;
    public static long ScalarLong(SqliteCommand command) => (long)(command.ExecuteScalar() ?? 0L);
}

internal readonly record struct ProviderDomainResult(long Id, long ProviderId, string Domain);
internal readonly record struct SenderHostResult(long Id, long ProviderDomainId, string Hostname);
internal readonly record struct SenderIpResult(long Id, long SenderHostId, string IpAddress);
internal readonly record struct ProviderSummary(long TotalMessages, long PassingMessages, long FailingMessages, long HostCount, long IpCount);

internal sealed class ProviderRow
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string ReviewStatus { get; set; } = "pending";
    public string ApprovedService { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public DateTime FirstSeen { get; set; }
    public DateTime LastSeen { get; set; }
}

internal sealed class ProviderDomainRow
{
    public long Id { get; set; }
    public long ProviderId { get; set; }
    public string Domain { get; set; } = string.Empty;
    public DateTime FirstSeen { get; set; }
    public DateTime LastSeen { get; set; }
}

internal sealed class SenderHostRow
{
    public long Id { get; set; }
    public long ProviderDomainId { get; set; }
    public string Hostname { get; set; } = string.Empty;
    public DateTime FirstSeen { get; set; }
    public DateTime LastSeen { get; set; }
}

internal sealed class SenderIpRow
{
    public long Id { get; set; }
    public long SenderHostId { get; set; }
    public string IpAddress { get; set; } = string.Empty;
    public DateTime FirstSeen { get; set; }
    public DateTime LastSeen { get; set; }
}

internal static class ProviderRepository
{
    public static long? FindByName(SqliteConnection connection, SqliteTransaction transaction, string name)
    {
        using var command = Db.Command(connection, transaction, "SELECT id FROM providers WHERE name = $name;");
        command.Add("$name", name);
        var result = command.ExecuteScalar();
        return result is null ? null : (long)result;
    }

    public static long Insert(SqliteConnection connection, SqliteTransaction transaction, ProviderRow row)
    {
        using var command = Db.Command(connection, transaction, """
INSERT INTO providers (name, review_status, approved_service, notes, first_seen, last_seen)
VALUES ($name, $review_status, $approved_service, $notes, $first_seen, $last_seen)
RETURNING id;
""");
        command.Add("$name", row.Name);
        command.Add("$review_status", row.ReviewStatus);
        command.Add("$approved_service", row.ApprovedService);
        command.Add("$notes", row.Notes);
        command.Add("$first_seen", Db.Date(row.FirstSeen));
        command.Add("$last_seen", Db.Date(row.LastSeen));
        return Db.ScalarLong(command);
    }

    public static bool ExistedInCurrentRun(SqliteConnection connection, SqliteTransaction transaction, long providerId, DateTime begin, DateTime end)
    {
        using var command = Db.Command(connection, transaction, "SELECT first_seen = $begin AND last_seen = $end FROM providers WHERE id = $id;");
        command.Add("$id", providerId);
        command.Add("$begin", Db.Date(begin));
        command.Add("$end", Db.Date(end));
        var result = command.ExecuteScalar();
        return Convert.ToInt64(result ?? 0, CultureInfo.InvariantCulture) == 0;
    }

    public static void Touch(SqliteConnection connection, SqliteTransaction transaction, long providerId, DateTime begin, DateTime end)
    {
        using var command = Db.Command(connection, transaction, """
UPDATE providers
SET first_seen = CASE WHEN first_seen > $begin THEN $begin ELSE first_seen END,
    last_seen = CASE WHEN last_seen < $end THEN $end ELSE last_seen END
WHERE id = $id;
""");
        command.Add("$id", providerId);
        command.Add("$begin", Db.Date(begin));
        command.Add("$end", Db.Date(end));
        command.ExecuteNonQuery();
    }

    public static List<ProviderRow> ListByStatus(SqliteConnection connection, string status)
    {
        using var command = Db.Command(connection, null, "SELECT id, name, review_status, approved_service, notes, first_seen, last_seen FROM providers WHERE review_status = $status ORDER BY last_seen DESC, name;");
        command.Add("$status", status);
        using var reader = command.ExecuteReader();
        var rows = new List<ProviderRow>();
        while (reader.Read())
        {
            rows.Add(new ProviderRow
            {
                Id = reader.GetInt64(0),
                Name = reader.GetString(1),
                ReviewStatus = reader.GetString(2),
                ApprovedService = reader.GetString(3),
                Notes = reader.GetString(4),
                FirstSeen = Db.ParseDate(reader.GetString(5)),
                LastSeen = Db.ParseDate(reader.GetString(6))
            });
        }
        return rows;
    }

    public static ProviderSummary GetSummary(SqliteConnection connection, long providerId)
    {
        using var command = Db.Command(connection, null, """
SELECT
    COALESCE(SUM(si.total_message_count), 0),
    COALESCE(SUM(si.passing_message_count), 0),
    COALESCE(SUM(si.failing_message_count), 0),
    COUNT(DISTINCT sh.id),
    COUNT(DISTINCT si.id)
FROM providers p
JOIN provider_domains pd ON pd.provider_id = p.id
JOIN sender_hosts sh ON sh.provider_domain_id = pd.id
JOIN sender_ips si ON si.sender_host_id = sh.id
WHERE p.id = $id;
""");
        command.Add("$id", providerId);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new ProviderSummary(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4))
            : new ProviderSummary(0, 0, 0, 0, 0);
    }

    public static void MergeImportedReview(SqliteConnection connection, SqliteTransaction transaction, long providerId, string reviewStatus, string approvedService, string notes, DateTime firstSeen, DateTime lastSeen)
    {
        using var command = Db.Command(connection, transaction, """
UPDATE providers
SET review_status = CASE
        WHEN review_status = 'pending' OR $review_status != 'pending' THEN $review_status
        ELSE review_status
    END,
    approved_service = CASE WHEN $approved_service <> '' THEN $approved_service ELSE approved_service END,
    notes = CASE WHEN $notes <> '' THEN $notes ELSE notes END,
    first_seen = CASE WHEN date($first_seen) < date(first_seen) THEN $first_seen ELSE first_seen END,
    last_seen = CASE WHEN date($last_seen) > date(last_seen) THEN $last_seen ELSE last_seen END
WHERE id = $id;
""");
        command.Add("$id", providerId);
        command.Add("$review_status", reviewStatus);
        command.Add("$approved_service", approvedService);
        command.Add("$notes", notes);
        command.Add("$first_seen", Db.Date(firstSeen));
        command.Add("$last_seen", Db.Date(lastSeen));
        command.ExecuteNonQuery();
    }

    public static void UpdateReview(SqliteConnection connection, long providerId, string status, string? approvedService, string? notes)
    {
        using var command = Db.Command(connection, null, """
UPDATE providers
SET review_status = $status,
    approved_service = CASE WHEN $approved_service <> '' THEN $approved_service ELSE approved_service END,
    notes = CASE WHEN $notes <> '' THEN $notes ELSE notes END
WHERE id = $id;
""");
        command.Add("$id", providerId);
        command.Add("$status", status);
        command.Add("$approved_service", approvedService ?? string.Empty);
        command.Add("$notes", notes ?? string.Empty);
        command.ExecuteNonQuery();
    }
}

internal static class ProviderDomainRepository
{
    public static ProviderDomainResult? FindByDomain(SqliteConnection connection, SqliteTransaction transaction, string domain)
    {
        using var command = Db.Command(connection, transaction, "SELECT id, provider_id, domain FROM provider_domains WHERE domain = $domain;");
        command.Add("$domain", domain);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new ProviderDomainResult(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2)) : null;
    }

    public static long Insert(SqliteConnection connection, SqliteTransaction transaction, ProviderDomainRow row)
    {
        using var command = Db.Command(connection, transaction, """
INSERT INTO provider_domains (provider_id, domain, first_seen, last_seen)
VALUES ($provider_id, $domain, $first_seen, $last_seen)
RETURNING id;
""");
        command.Add("$provider_id", row.ProviderId);
        command.Add("$domain", row.Domain);
        command.Add("$first_seen", Db.Date(row.FirstSeen));
        command.Add("$last_seen", Db.Date(row.LastSeen));
        return Db.ScalarLong(command);
    }

    public static void Touch(SqliteConnection connection, SqliteTransaction transaction, long id, DateTime begin, DateTime end)
    {
        using var command = Db.Command(connection, transaction, """
UPDATE provider_domains
SET first_seen = CASE WHEN first_seen > $begin THEN $begin ELSE first_seen END,
    last_seen = CASE WHEN last_seen < $end THEN $end ELSE last_seen END
WHERE id = $id;
""");
        command.Add("$id", id);
        command.Add("$begin", Db.Date(begin));
        command.Add("$end", Db.Date(end));
        command.ExecuteNonQuery();
    }

    public static List<ProviderDomainRow> ListForProvider(SqliteConnection connection, long providerId)
    {
        using var command = Db.Command(connection, null, "SELECT id, provider_id, domain, first_seen, last_seen FROM provider_domains WHERE provider_id = $provider_id ORDER BY domain;");
        command.Add("$provider_id", providerId);
        using var reader = command.ExecuteReader();
        var rows = new List<ProviderDomainRow>();
        while (reader.Read())
        {
            rows.Add(new ProviderDomainRow
            {
                Id = reader.GetInt64(0),
                ProviderId = reader.GetInt64(1),
                Domain = reader.GetString(2),
                FirstSeen = Db.ParseDate(reader.GetString(3)),
                LastSeen = Db.ParseDate(reader.GetString(4))
            });
        }
        return rows;
    }
}

internal static class SenderHostRepository
{
    public static SenderHostResult? FindByHostname(SqliteConnection connection, SqliteTransaction transaction, string hostname)
    {
        using var command = Db.Command(connection, transaction, "SELECT id, provider_domain_id, hostname FROM sender_hosts WHERE hostname = $hostname;");
        command.Add("$hostname", hostname);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new SenderHostResult(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2)) : null;
    }

    public static long Insert(SqliteConnection connection, SqliteTransaction transaction, SenderHostRow row)
    {
        using var command = Db.Command(connection, transaction, """
INSERT INTO sender_hosts (provider_domain_id, hostname, first_seen, last_seen)
VALUES ($provider_domain_id, $hostname, $first_seen, $last_seen)
RETURNING id;
""");
        command.Add("$provider_domain_id", row.ProviderDomainId);
        command.Add("$hostname", row.Hostname);
        command.Add("$first_seen", Db.Date(row.FirstSeen));
        command.Add("$last_seen", Db.Date(row.LastSeen));
        return Db.ScalarLong(command);
    }

    public static void Touch(SqliteConnection connection, SqliteTransaction transaction, long id, DateTime begin, DateTime end)
    {
        using var command = Db.Command(connection, transaction, """
UPDATE sender_hosts
SET first_seen = CASE WHEN first_seen > $begin THEN $begin ELSE first_seen END,
    last_seen = CASE WHEN last_seen < $end THEN $end ELSE last_seen END
WHERE id = $id;
""");
        command.Add("$id", id);
        command.Add("$begin", Db.Date(begin));
        command.Add("$end", Db.Date(end));
        command.ExecuteNonQuery();
    }
}

internal static class SenderIpRepository
{
    public static SenderIpResult? FindByIp(SqliteConnection connection, SqliteTransaction transaction, string ipAddress)
    {
        using var command = Db.Command(connection, transaction, "SELECT id, sender_host_id, ip_address FROM sender_ips WHERE ip_address = $ip;");
        command.Add("$ip", ipAddress);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new SenderIpResult(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2)) : null;
    }

    public static long Insert(SqliteConnection connection, SqliteTransaction transaction, SenderIpRow row)
    {
        using var command = Db.Command(connection, transaction, """
INSERT INTO sender_ips (sender_host_id, ip_address, first_seen, last_seen)
VALUES ($sender_host_id, $ip_address, $first_seen, $last_seen)
RETURNING id;
""");
        command.Add("$sender_host_id", row.SenderHostId);
        command.Add("$ip_address", row.IpAddress);
        command.Add("$first_seen", Db.Date(row.FirstSeen));
        command.Add("$last_seen", Db.Date(row.LastSeen));
        return Db.ScalarLong(command);
    }

    public static void UpdateCounters(SqliteConnection connection, SqliteTransaction transaction, long id, DmarcReport report, DmarcRecord record)
    {
        using var command = Db.Command(connection, transaction, """
UPDATE sender_ips
SET first_seen = CASE WHEN first_seen > $begin THEN $begin ELSE first_seen END,
    last_seen = CASE WHEN last_seen < $end THEN $end ELSE last_seen END,
    last_failure_seen = CASE WHEN $failed = 1 AND (last_failure_seen IS NULL OR last_failure_seen < $end) THEN $end ELSE last_failure_seen END,
    total_message_count = total_message_count + $count,
    report_count = report_count + 1,
    passing_message_count = passing_message_count + $passing_count,
    failing_message_count = failing_message_count + $failing_count,
    last_spf_result = $spf,
    last_dkim_result = $dkim,
    last_disposition = $disposition,
    last_reporting_org = $reporting_org
WHERE id = $id;
""");
        AddCounterParameters(command, id, report, record);
        command.ExecuteNonQuery();
    }

    public static void MergeImportedCounters(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long id,
        DateTime firstSeen,
        DateTime lastSeen,
        DateTime? lastFailureSeen,
        long totalMessages,
        long reportCount,
        long passingMessages,
        long failingMessages,
        string lastSpfResult,
        string lastDkimResult,
        string lastDisposition,
        string lastReportingOrg)
    {
        using var command = Db.Command(connection, transaction, """
UPDATE sender_ips
SET first_seen = CASE WHEN date($first_seen) < date(first_seen) THEN $first_seen ELSE first_seen END,
    last_seen = CASE WHEN date($last_seen) > date(last_seen) THEN $last_seen ELSE last_seen END,
    last_failure_seen = CASE
        WHEN $last_failure_seen IS NOT NULL AND (last_failure_seen IS NULL OR date($last_failure_seen) > date(last_failure_seen)) THEN $last_failure_seen
        ELSE last_failure_seen
    END,
    total_message_count = CASE WHEN $total_message_count > total_message_count THEN $total_message_count ELSE total_message_count END,
    report_count = CASE WHEN $report_count > report_count THEN $report_count ELSE report_count END,
    passing_message_count = CASE WHEN $passing_message_count > passing_message_count THEN $passing_message_count ELSE passing_message_count END,
    failing_message_count = CASE WHEN $failing_message_count > failing_message_count THEN $failing_message_count ELSE failing_message_count END,
    last_spf_result = CASE WHEN $last_spf_result <> '' THEN $last_spf_result ELSE last_spf_result END,
    last_dkim_result = CASE WHEN $last_dkim_result <> '' THEN $last_dkim_result ELSE last_dkim_result END,
    last_disposition = CASE WHEN $last_disposition <> '' THEN $last_disposition ELSE last_disposition END,
    last_reporting_org = CASE WHEN $last_reporting_org <> '' THEN $last_reporting_org ELSE last_reporting_org END
WHERE id = $id;
""");
        command.Add("$id", id);
        command.Add("$first_seen", Db.Date(firstSeen));
        command.Add("$last_seen", Db.Date(lastSeen));
        command.Add("$last_failure_seen", lastFailureSeen.HasValue ? Db.Date(lastFailureSeen.Value) : null);
        command.Add("$total_message_count", totalMessages);
        command.Add("$report_count", reportCount);
        command.Add("$passing_message_count", passingMessages);
        command.Add("$failing_message_count", failingMessages);
        command.Add("$last_spf_result", lastSpfResult);
        command.Add("$last_dkim_result", lastDkimResult);
        command.Add("$last_disposition", lastDisposition);
        command.Add("$last_reporting_org", lastReportingOrg);
        command.ExecuteNonQuery();
    }

    internal static void AddCounterParameters(SqliteCommand command, long id, DmarcReport report, DmarcRecord record)
    {
        command.Add("$id", id);
        command.Add("$begin", Db.Date(report.ReportBegin));
        command.Add("$end", Db.Date(report.ReportEnd));
        command.Add("$failed", record.DmarcPassed ? 0 : 1);
        command.Add("$count", record.Count);
        command.Add("$passing_count", record.DmarcPassed ? record.Count : 0);
        command.Add("$failing_count", record.DmarcPassed ? 0 : record.Count);
        command.Add("$spf", record.SpfResult);
        command.Add("$dkim", record.DkimResult);
        command.Add("$disposition", record.Disposition);
        command.Add("$reporting_org", report.ReportingOrg);
    }
}

internal static class MonthlyActivityRepository
{
    public static void Upsert(SqliteConnection connection, SqliteTransaction transaction, string yearMonth, long providerId, long providerDomainId, long senderHostId, long senderIpId, DmarcReport report, DmarcRecord record)
    {
        using var insert = Db.Command(connection, transaction, """
INSERT INTO monthly_activity (
    year_month, provider_id, provider_domain_id, sender_host_id, sender_ip_id,
    first_seen, last_seen, last_failure_seen, total_message_count, report_count,
    passing_message_count, failing_message_count, last_spf_result, last_dkim_result,
    last_disposition, last_reporting_org
)
VALUES (
    $year_month, $provider_id, $provider_domain_id, $sender_host_id, $sender_ip_id,
    $begin, $end, CASE WHEN $failed = 1 THEN $end ELSE NULL END, $count, 1,
    $passing_count, $failing_count, $spf, $dkim, $disposition, $reporting_org
)
ON CONFLICT(year_month, sender_ip_id) DO UPDATE SET
    first_seen = CASE WHEN first_seen > excluded.first_seen THEN excluded.first_seen ELSE first_seen END,
    last_seen = CASE WHEN last_seen < excluded.last_seen THEN excluded.last_seen ELSE last_seen END,
    last_failure_seen = CASE
        WHEN excluded.last_failure_seen IS NOT NULL AND (last_failure_seen IS NULL OR last_failure_seen < excluded.last_failure_seen) THEN excluded.last_failure_seen
        ELSE last_failure_seen
    END,
    total_message_count = total_message_count + excluded.total_message_count,
    report_count = report_count + 1,
    passing_message_count = passing_message_count + excluded.passing_message_count,
    failing_message_count = failing_message_count + excluded.failing_message_count,
    last_spf_result = excluded.last_spf_result,
    last_dkim_result = excluded.last_dkim_result,
    last_disposition = excluded.last_disposition,
    last_reporting_org = excluded.last_reporting_org;
""");
        insert.Add("$year_month", yearMonth);
        insert.Add("$provider_id", providerId);
        insert.Add("$provider_domain_id", providerDomainId);
        insert.Add("$sender_host_id", senderHostId);
        insert.Add("$sender_ip_id", senderIpId);
        SenderIpRepository.AddCounterParameters(insert, senderIpId, report, record);
        insert.ExecuteNonQuery();
    }
}

internal sealed class ProcessedReportRow
{
    public string ReportId { get; set; } = string.Empty;
    public string ReportingOrg { get; set; } = string.Empty;
    public string ReportingEmail { get; set; } = string.Empty;
    public string SourceFileName { get; set; } = string.Empty;
    public string SourceFileHash { get; set; } = string.Empty;
    public string SourceHint { get; set; } = string.Empty;
    public DateTime BeginDate { get; set; }
    public DateTime EndDate { get; set; }
    public string ProcessingStatus { get; set; } = string.Empty;
    public string ErrorMessage { get; set; } = string.Empty;
}

internal static class ProcessedReportRepository
{
    public static long? FindByReportId(SqliteConnection connection, SqliteTransaction transaction, string reportId)
    {
        using var command = Db.Command(connection, transaction, "SELECT id FROM processed_reports WHERE report_id = $report_id AND processing_status = 'processed' LIMIT 1;");
        command.Add("$report_id", reportId);
        var result = command.ExecuteScalar();
        return result is null ? null : (long)result;
    }

    public static long Insert(SqliteConnection connection, SqliteTransaction transaction, ProcessedReportRow row)
    {
        using var command = Db.Command(connection, transaction, """
INSERT INTO processed_reports (
    report_id, reporting_org, reporting_email, source_file_name, source_file_hash,
    source_hint, begin_date, end_date, processed_at, processing_status, error_message
)
VALUES (
    $report_id, $reporting_org, $reporting_email, $source_file_name, $source_file_hash,
    $source_hint, $begin_date, $end_date, $processed_at, $processing_status, $error_message
)
RETURNING id;
""");
        command.Add("$report_id", row.ReportId);
        command.Add("$reporting_org", row.ReportingOrg);
        command.Add("$reporting_email", row.ReportingEmail);
        command.Add("$source_file_name", row.SourceFileName);
        command.Add("$source_file_hash", row.SourceFileHash);
        command.Add("$source_hint", row.SourceHint);
        command.Add("$begin_date", Db.Date(row.BeginDate));
        command.Add("$end_date", Db.Date(row.EndDate));
        command.Add("$processed_at", DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
        command.Add("$processing_status", row.ProcessingStatus);
        command.Add("$error_message", row.ErrorMessage);
        return Db.ScalarLong(command);
    }
}

internal sealed class DmarcFailureRow
{
    public long ProcessedReportId { get; set; }
    public long ProviderId { get; set; }
    public long ProviderDomainId { get; set; }
    public long SenderHostId { get; set; }
    public long SenderIpId { get; set; }
    public string SourceIp { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string HeaderFrom { get; set; } = string.Empty;
    public string SpfDomain { get; set; } = string.Empty;
    public string SpfResult { get; set; } = string.Empty;
    public string DkimDomain { get; set; } = string.Empty;
    public string DkimResult { get; set; } = string.Empty;
    public string DmarcSpfResult { get; set; } = string.Empty;
    public string DmarcDkimResult { get; set; } = string.Empty;
    public string Disposition { get; set; } = string.Empty;
    public int MessageCount { get; set; }
    public DateTime ReportBeginDate { get; set; }
    public DateTime ReportEndDate { get; set; }
    public string ReportingOrg { get; set; } = string.Empty;
}

internal static class DmarcFailureRepository
{
    public static void Insert(SqliteConnection connection, SqliteTransaction transaction, DmarcFailureRow row)
    {
        using var command = Db.Command(connection, transaction, """
INSERT INTO dmarc_failures (
    processed_report_id, provider_id, provider_domain_id, sender_host_id, sender_ip_id,
    source_ip, hostname, header_from, spf_domain, spf_result, dkim_domain, dkim_result,
    dmarc_spf_result, dmarc_dkim_result, disposition, message_count, report_begin_date,
    report_end_date, reporting_org, created_at
)
VALUES (
    $processed_report_id, $provider_id, $provider_domain_id, $sender_host_id, $sender_ip_id,
    $source_ip, $hostname, $header_from, $spf_domain, $spf_result, $dkim_domain, $dkim_result,
    $dmarc_spf_result, $dmarc_dkim_result, $disposition, $message_count, $report_begin_date,
    $report_end_date, $reporting_org, $created_at
);
""");
        command.Add("$processed_report_id", row.ProcessedReportId);
        command.Add("$provider_id", row.ProviderId);
        command.Add("$provider_domain_id", row.ProviderDomainId);
        command.Add("$sender_host_id", row.SenderHostId);
        command.Add("$sender_ip_id", row.SenderIpId);
        command.Add("$source_ip", row.SourceIp);
        command.Add("$hostname", row.Hostname);
        command.Add("$header_from", row.HeaderFrom);
        command.Add("$spf_domain", row.SpfDomain);
        command.Add("$spf_result", row.SpfResult);
        command.Add("$dkim_domain", row.DkimDomain);
        command.Add("$dkim_result", row.DkimResult);
        command.Add("$dmarc_spf_result", row.DmarcSpfResult);
        command.Add("$dmarc_dkim_result", row.DmarcDkimResult);
        command.Add("$disposition", row.Disposition);
        command.Add("$message_count", row.MessageCount);
        command.Add("$report_begin_date", Db.Date(row.ReportBeginDate));
        command.Add("$report_end_date", Db.Date(row.ReportEndDate));
        command.Add("$reporting_org", row.ReportingOrg);
        command.Add("$created_at", DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }
}

internal sealed class MonthlyComplianceRow
{
    public string YearMonth { get; set; } = string.Empty;
    public string ProviderName { get; set; } = string.Empty;
    public string ProviderDomain { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string SourceIp { get; set; } = string.Empty;
    public string ApprovedService { get; set; } = string.Empty;
    public string ReviewStatus { get; set; } = string.Empty;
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

internal static class MonthlyComplianceRepository
{
    public static List<MonthlyComplianceRow> List(SqliteConnection connection, string month)
    {
        using var command = Db.Command(connection, null, """
SELECT
    ma.year_month, p.name, pd.domain, sh.hostname, si.ip_address,
    p.approved_service, p.review_status, ma.first_seen, ma.last_seen, ma.last_failure_seen,
    ma.total_message_count, ma.report_count, ma.passing_message_count, ma.failing_message_count,
    ma.last_spf_result, ma.last_dkim_result, ma.last_disposition, ma.last_reporting_org, p.notes
FROM monthly_activity ma
JOIN providers p ON p.id = ma.provider_id
JOIN provider_domains pd ON pd.id = ma.provider_domain_id
JOIN sender_hosts sh ON sh.id = ma.sender_host_id
JOIN sender_ips si ON si.id = ma.sender_ip_id
WHERE ma.year_month = $month
ORDER BY p.review_status, p.name, ma.total_message_count DESC;
""");
        command.Add("$month", month);
        using var reader = command.ExecuteReader();
        var rows = new List<MonthlyComplianceRow>();
        while (reader.Read())
        {
            rows.Add(new MonthlyComplianceRow
            {
                YearMonth = reader.GetString(0),
                ProviderName = reader.GetString(1),
                ProviderDomain = reader.GetString(2),
                Hostname = reader.GetString(3),
                SourceIp = reader.GetString(4),
                ApprovedService = reader.GetString(5),
                ReviewStatus = reader.GetString(6),
                FirstSeen = Db.ParseDate(reader.GetString(7)),
                LastSeen = Db.ParseDate(reader.GetString(8)),
                LastFailureSeen = reader.IsDBNull(9) ? null : Db.ParseDate(reader.GetString(9)),
                TotalMessageCount = reader.GetInt32(10),
                ReportCount = reader.GetInt32(11),
                PassingMessageCount = reader.GetInt32(12),
                FailingMessageCount = reader.GetInt32(13),
                LastSpfResult = reader.GetString(14),
                LastDkimResult = reader.GetString(15),
                LastDisposition = reader.GetString(16),
                LastReportingOrg = reader.GetString(17),
                Notes = reader.GetString(18)
            });
        }
        return rows;
    }
}

internal static class MonthlyComplianceCsv
{
    private static readonly string[] Headers =
    [
        "year_month", "provider", "provider_domain", "hostname", "source_ip", "approved_service",
        "review_status", "first_seen_in_month", "last_seen_in_month", "last_failure_seen_in_month",
        "total_message_count", "report_count", "passing_message_count", "failing_message_count",
        "last_spf_result", "last_dkim_result", "last_disposition", "last_reporting_org", "notes"
    ];

    public static void Write(string path, IEnumerable<MonthlyComplianceRow> rows)
    {
        using var writer = new StreamWriter(path, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        writer.WriteLine(string.Join(',', Headers));
        foreach (var row in rows)
        {
            writer.WriteLine(string.Join(',',
                Csv.Escape(row.YearMonth),
                Csv.Escape(row.ProviderName),
                Csv.Escape(row.ProviderDomain),
                Csv.Escape(row.Hostname),
                Csv.Escape(row.SourceIp),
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
        if (extension == ".xml") return new TemporaryExtraction(reportPath, null);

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
    public string ReportingEmail { get; init; } = string.Empty;
    public DateTime ReportBegin { get; init; }
    public DateTime ReportEnd { get; init; }
    public List<DmarcRecord> Records { get; init; } = [];
}

internal sealed class DmarcRecord
{
    public string SourceIp { get; init; } = string.Empty;
    public int Count { get; init; }
    public string HeaderFrom { get; init; } = string.Empty;
    public string SpfDomain { get; init; } = string.Empty;
    public string SpfResult { get; init; } = string.Empty;
    public string DkimDomain { get; init; } = string.Empty;
    public string DkimResult { get; init; } = string.Empty;
    public string PolicySpfResult { get; init; } = string.Empty;
    public string PolicyDkimResult { get; init; } = string.Empty;
    public string Disposition { get; init; } = string.Empty;
    public bool DmarcPassed => PolicySpfResult.Equals("pass", StringComparison.OrdinalIgnoreCase) || PolicyDkimResult.Equals("pass", StringComparison.OrdinalIgnoreCase);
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
                var identifiers = record.ElementByLocalName("identifiers");
                var authResults = record.ElementByLocalName("auth_results");
                var spf = authResults?.ElementByLocalName("spf");
                var dkim = authResults?.ElementByLocalName("dkim");

                return new DmarcRecord
                {
                    SourceIp = row.ElementValue("source_ip"),
                    Count = int.Parse(row.ElementValue("count"), CultureInfo.InvariantCulture),
                    HeaderFrom = identifiers?.ElementValue("header_from") ?? string.Empty,
                    SpfDomain = spf?.ElementValue("domain") ?? string.Empty,
                    SpfResult = spf?.ElementValue("result") ?? string.Empty,
                    DkimDomain = dkim?.ElementValue("domain") ?? string.Empty,
                    DkimResult = dkim?.ElementValue("result") ?? string.Empty,
                    PolicySpfResult = policy.ElementValue("spf"),
                    PolicyDkimResult = policy.ElementValue("dkim"),
                    Disposition = policy.ElementValue("disposition")
                };
            })
            .Where(r => !string.IsNullOrWhiteSpace(r.SourceIp))
            .ToList();

        return new DmarcReport
        {
            ReportId = metadata.ElementValue("report_id"),
            ReportingOrg = metadata.ElementValue("org_name"),
            ReportingEmail = metadata.ElementValue("email"),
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

internal static class Csv
{
    public static string ToDate(DateTime value) => value == default ? string.Empty : value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string Escape(string value)
    {
        value ??= string.Empty;
        if (!value.Contains(',') && !value.Contains('"') && !value.Contains('\n') && !value.Contains('\r')) return value;
        return $"\"{value.Replace("\"", "\"\"")}\"";
    }

    public static List<string> ParseLine(string line)
    {
        var values = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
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
            else if (ch == ',' && !inQuotes)
            {
                values.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        values.Add(current.ToString());
        return values;
    }

    public static string Get(IReadOnlyList<string> values, IReadOnlyDictionary<string, int> headers, params string[] names)
    {
        foreach (var name in names)
        {
            if (headers.TryGetValue(name, out var index) && index >= 0 && index < values.Count)
            {
                return values[index];
            }
        }

        return string.Empty;
    }

    public static long GetLong(IReadOnlyList<string> values, IReadOnlyDictionary<string, int> headers, params string[] names)
    {
        var value = Get(values, headers, names);
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
    }

    public static DateTime GetDate(IReadOnlyList<string> values, IReadOnlyDictionary<string, int> headers, DateTime fallback, params string[] names)
    {
        var value = Get(values, headers, names);
        if (DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) return parsed.Date;
        if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out parsed)) return parsed.Date;
        return fallback.Date;
    }

    public static DateTime? GetNullableDate(IReadOnlyList<string> values, IReadOnlyDictionary<string, int> headers, params string[] names)
    {
        var value = Get(values, headers, names);
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) return parsed.Date;
        if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out parsed)) return parsed.Date;
        return null;
    }
}

internal static class DnsLookup
{
    public static async Task<string> ResolveAsync(string ipAddress)
    {
        try
        {
            var entry = await Dns.GetHostEntryAsync(ipAddress);
            return entry.HostName?.TrimEnd('.').ToLowerInvariant() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}

internal static class DomainNormalizer
{
    public static string GetProviderDomain(string hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname)) return "unknown";
        var parts = hostname.Trim().TrimEnd('.').ToLowerInvariant().Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return hostname.ToLowerInvariant();
        return $"{parts[^2]}.{parts[^1]}";
    }
}

internal static class ProviderGuess
{
    public static string Guess(string hostname, string providerDomain)
    {
        var h = hostname.ToLowerInvariant();
        var d = providerDomain.ToLowerInvariant();

        if (h.Contains("google") || h.Contains("1e100.net") || d is "google.com" or "1e100.net") return "Google";
        if (h.Contains("outlook") || h.Contains("protection.outlook") || h.Contains("microsoft") || d.Contains("outlook") || d.Contains("microsoft")) return "Microsoft";
        if (h.Contains("mailgun") || d.Contains("mailgun")) return "Mailgun";
        if (h.Contains("sendgrid") || d.Contains("sendgrid")) return "SendGrid";
        if (h.Contains("amazonses") || h.Contains("amazonaws") || d.Contains("amazonaws")) return "Amazon SES";
        if (h.Contains("knowbe4") || d.Contains("knowbe4")) return "KnowBe4";
        if (h.Contains("pipedrive") || d.Contains("pipedrive")) return "Pipedrive";
        if (h.Contains("salesforce") || d.Contains("salesforce")) return "Salesforce";
        if (h.Contains("hubspot") || d.Contains("hubspot")) return "HubSpot";
        if (h.Contains("mailchimp") || h.Contains("mandrill") || d.Contains("mailchimp") || d.Contains("mandrill")) return "Mailchimp/Mandrill";
        if (h.Contains("postmark") || d.Contains("postmark")) return "Postmark";
        if (h.Contains("sparkpost") || d.Contains("sparkpost")) return "SparkPost";
        if (d == "unknown") return "Unknown";
        return d;
    }
}

internal static class FileHash
{
    public static string Sha256(string path)
    {
        using var sha = SHA256.Create();
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }
}
