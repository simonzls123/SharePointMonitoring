using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Access.Collector
{
    /// <summary>
    /// Read-only SharePoint OM platform health:
    /// Health Analyzer reports, timer-job history and service-instance status.
    /// The collector never changes a SharePoint object.
    /// </summary>
    public static class PlatformHealthCollector
    {
        public static PlatformHealthPayload Collect(CollectorOptions options, Action<string> log)
        {
            var payload = new PlatformHealthPayload
            {
                AgentId = options.CollectorId,
                MachineName = Environment.MachineName,
                CollectedAtUtc = DateTime.UtcNow
            };

#if SHAREPOINT_SOM
            var reasons = new List<string>();
            try
            {
                var farm = Microsoft.SharePoint.Administration.SPFarm.Local;
                if (farm == null)
                {
                    payload.Reasons = "SPFarm.Local unavailable";
                    return payload;
                }
                payload.FarmId = farm.Id.ToString();

                var farmServices = new List<Microsoft.SharePoint.Administration.SPService>();
                try
                {
                    foreach (Microsoft.SharePoint.Administration.SPService service in farm.Services)
                        farmServices.Add(service);
                }
                catch (Exception ex)
                {
                    reasons.Add("Farm services unavailable: " + ex.Message);
                }
                var instances = new List<Microsoft.SharePoint.Administration.SPServiceInstance>();
                try
                {
                    foreach (var service in farmServices)
                    {
                        try
                        {
                            foreach (Microsoft.SharePoint.Administration.SPServiceInstance instance in service.Instances)
                                instances.Add(instance);
                        }
                        catch { }
                    }
                }
                catch (Exception ex) { reasons.Add("Service instances unavailable: " + ex.Message); }
                var localInstances = instances.Where(IsLocal).ToList();
                if (localInstances.Count > 0) instances = localInstances;

                // Service applications cover Office Online / Search / Secure Store and are
                // separate from Windows service instances. Missing values stay NULL.
                var serviceApps = new List<Microsoft.SharePoint.Administration.SPServiceApplication>();
                try
                {
                    serviceApps = CollectServiceApplications(farmServices);
                }
                catch (Exception ex)
                {
                    reasons.Add("Service applications unavailable: " + ex.Message);
                }
                foreach (var app in serviceApps)
                {
                    var appType = app.GetType().FullName ?? app.GetType().Name;
                    var appName = string.IsNullOrWhiteSpace(app.Name) ? appType : app.Name;
                    var status = app.Status.ToString();
                    payload.ServiceStatuses.Add(new PlatformServiceStatusPayload
                    {
                        ServiceName = appName,
                        ServiceType = appType,
                        Status = status,
                        Healthy = IsOnlineStatus(status)
                    });
                }

                var searchAppObject = serviceApps
                    .FirstOrDefault(x => Contains(x.GetType().FullName, "SearchServiceApplication"));
                if (searchAppObject != null)
                {
                    payload.SearchCrawlStatus = ReadMemberText(searchAppObject, "CrawlStatus", "LastCrawlStatus");
                    payload.SearchCrawlDurationMinutes = ReadMemberInt(searchAppObject,
                        "CrawlDurationMinutes", "LastCrawlDurationMinutes", "CrawlDuration");
                    payload.SearchQueryErrorCount = ReadMemberInt(searchAppObject,
                        "QueryErrorCount", "SearchQueryErrorCount");
                    payload.SearchCrawlErrorCount = ReadMemberInt(searchAppObject,
                        "CrawlErrorCount", "SearchCrawlErrorCount");
                }

                var officeApps = payload.ServiceStatuses
                    .Where(x => IsOfficeOnlineService(x.ServiceName) || IsOfficeOnlineService(x.ServiceType))
                    .ToList();
                if (officeApps.Count > 0)
                {
                    payload.OfficeOnlineHealthy = officeApps.All(x => x.Healthy == true);
                    payload.OfficeOnlineStatus = string.Join(", ",
                        officeApps.Select(x => $"{x.ServiceName}={x.Status}"));
                }

                var web = instances.FirstOrDefault(x => Eq(x.TypeName, "Microsoft SharePoint Foundation Web Application"));
                var timer = instances.FirstOrDefault(x => Eq(x.TypeName, "Microsoft SharePoint Foundation Workflow Timer Service"));
                payload.WfeServiceHealthy = web != null && timer != null
                    ? IsOnline(web) && IsOnline(timer)
                    : (bool?)null;

                var searchInstances = instances.Where(x => Eq(x.TypeName, "SharePoint Server Search")).ToList();
                payload.SearchServiceStatus = searchInstances.Count == 0
                    ? null
                    : string.Join(",", searchInstances.Select(x => x.Status.ToString()).Distinct());
                payload.SearchServiceHealthy = searchInstances.Count == 0
                    ? (bool?)null
                    : searchInstances.All(IsOnline);
                foreach (var candidate in instances.Where(x => Contains(x.TypeName, "Search")))
                    reasons.Add(string.Format("Search candidate {0}/{1}={2}",
                        candidate.TypeName, candidate.Server == null ? "?" : candidate.Server.Name,
                        candidate.Status));

                var cache = instances.FirstOrDefault(x => Contains(x.TypeName, "Distributed Cache"))
                            ?? instances.FirstOrDefault(x => Contains(x.TypeName, "AppFabric"));
                payload.DistributedCacheStatus = cache == null ? null : cache.Status.ToString();
                payload.DistributedCacheHealthy = cache == null ? (bool?)null : IsOnline(cache);

                var reports = FindHealthReports(farm, log);
                if (reports == null)
                {
                    reasons.Add("Health Analyzer reports list unavailable");
                }
                else
                {
                    var critical = 0;
                    var warning = 0;
                    var success = 0;
                    var criticalTitles = new List<string>();
                    var warningTitles = new List<string>();
                    foreach (var item in reports)
                    {
                        var severity = Convert.ToString(item["HealthReportSeverity"]) ?? string.Empty;
                        var title = SafeField(item, "Title") ?? "(untitled)";
                        var finding = new PlatformHealthFindingPayload
                        {
                            Title = title,
                            Severity = severity,
                            Category = SafeField(item, "HealthReportCategory"),
                            Explanation = SafeField(item, "HealthReportExplanation"),
                            Remedy = SafeField(item, "HealthReportRemedy"),
                            ReportStatus = SafeField(item, "HealthReportStatus") ?? SafeField(item, "Status")
                        };
                        payload.HealthFindings.Add(finding);
                        if (IsCritical(severity))
                        {
                            critical++;
                            if (criticalTitles.Count < 3)
                                criticalTitles.Add(title);
                        }
                        else if (IsWarning(severity))
                        {
                            warning++;
                            if (warningTitles.Count < 3)
                                warningTitles.Add(title);
                        }
                        else if (IsSuccess(severity)) success++;
                    }
                    payload.HealthAnalyzerCriticalCount = critical;
                    payload.HealthAnalyzerWarningCount = warning;
                    payload.HealthAnalyzerSuccessCount = success;
                    reasons.Add(string.Format("Health Analyzer reports={0} critical={1} warning={2}", reports.Count, critical, warning));
                    if (criticalTitles.Count > 0) reasons.Add("Critical: " + string.Join(" | ", criticalTitles));
                    if (warningTitles.Count > 0) reasons.Add("Warning: " + string.Join(" | ", warningTitles));
                }

                CountTimerHistory(farm, payload, reasons);
                if (payload.SearchServiceStatus != null)
                    reasons.Add("Search service=" + payload.SearchServiceStatus);
                if (payload.DistributedCacheStatus != null)
                    reasons.Add("Distributed Cache=" + payload.DistributedCacheStatus);
                if (payload.WfeServiceHealthy.HasValue)
                    reasons.Add("WFE/timer service healthy=" + payload.WfeServiceHealthy.Value);
            }
            catch (Exception ex)
            {
                reasons.Add("OM collection failed: " + ex.Message);
                log("平台健康采集失败：" + ex);
            }
            payload.Reasons = string.Join("; ", reasons);
#else
            payload.Reasons = "non-SOM build; platform health skipped";
            log("平台健康源未编译（需要 -p:EnableSharePointSom=true）：跳过");
#endif
            return payload;
        }

#if SHAREPOINT_SOM
        private static List<Microsoft.SharePoint.SPListItem>? FindHealthReports(
            Microsoft.SharePoint.Administration.SPFarm farm, Action<string> log)
        {
            try
            {
                foreach (Microsoft.SharePoint.Administration.SPService service in farm.Services)
                {
                    var ws = service as Microsoft.SharePoint.Administration.SPWebService;
                    if (ws == null) continue;
                    foreach (Microsoft.SharePoint.Administration.SPWebApplication app in ws.WebApplications)
                    {
                        if (!app.IsAdministrationWebApplication) continue;
                        foreach (Microsoft.SharePoint.SPSite site in app.Sites)
                        {
                            foreach (Microsoft.SharePoint.SPList list in site.RootWeb.Lists)
                            {
                                if (list.GetType().FullName ==
                                    "Microsoft.SharePoint.Administration.Health.SPHealthReportsList")
                                {
                                    var items = new List<Microsoft.SharePoint.SPListItem>();
                                    foreach (Microsoft.SharePoint.SPListItem item in list.Items) items.Add(item);
                                    log("平台健康：Health Reports 列表项=" + items.Count);
                                    return items;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                log("平台健康：Health Reports 读取失败 " + ex.Message);
            }
            return null;
        }

        private static void CountTimerHistory(
            Microsoft.SharePoint.Administration.SPFarm farm,
            PlatformHealthPayload payload,
            List<string> reasons)
        {
            try
            {
                var cutoff = DateTime.UtcNow.AddHours(-24);
                var total = 0;
                var failed = 0;
                var succeeded = 0;
                var scanned = 0;
                foreach (Microsoft.SharePoint.Administration.SPJobHistory entry in farm.TimerService.JobHistoryEntries)
                {
                    scanned++;
                    if (entry.StartTime < cutoff) continue;
                    total++;
                    var status = entry.Status.ToString();
                    if (Contains(status, "Fail") || Contains(status, "Abort")) failed++;
                    else if (Contains(status, "Succeed")) succeeded++;
                    if (scanned >= 5000) break;
                }
                payload.TimerJobHistoryCount = total;
                payload.TimerJobFailureCount = failed;
                payload.TimerJobSucceededCount = succeeded;
                reasons.Add(string.Format("Timer history={0} failed={1} succeeded={2}", total, failed, succeeded));
            }
            catch (Exception ex)
            {
                reasons.Add("Timer history unavailable: " + ex.Message);
            }
        }

        /// <summary>
        /// SP2013/2016/2019 OM exposes service applications on the SPWebService object,
        /// not directly on SPFarm. Reflection keeps the collector compatible with farms
        /// where the concrete property name differs between cumulative updates.
        /// </summary>
        private static List<Microsoft.SharePoint.Administration.SPServiceApplication> CollectServiceApplications(
            IReadOnlyCollection<Microsoft.SharePoint.Administration.SPService> services)
        {
            var result = new List<Microsoft.SharePoint.Administration.SPServiceApplication>();
            foreach (var service in services)
            {
                try
                {
                    var property = service.GetType().GetProperty("Applications",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase)
                        ?? service.GetType().GetProperty("ServiceApplications",
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
                    if (property?.GetValue(service) is not System.Collections.IEnumerable applications) continue;
                    foreach (var value in applications)
                    {
                        if (value is Microsoft.SharePoint.Administration.SPServiceApplication application)
                            result.Add(application);
                    }
                }
                catch { }
            }
            return result;
        }

        private static bool IsOnline(Microsoft.SharePoint.Administration.SPServiceInstance instance)
            => Eq(instance.Status.ToString(), "Online");

        private static bool IsOnlineStatus(string? status)
            => Eq(status, "Online") || Eq(status, "Provisioned") || Eq(status, "Running");

        private static bool IsOfficeOnlineService(string? value)
            => Contains(value, "Word Viewing") || Contains(value, "PowerPoint Service")
               || Contains(value, "Excel Calculation") || Contains(value, "Office Web Apps")
               || Contains(value, "Office Online");

        private static string? SafeField(Microsoft.SharePoint.SPListItem item, string fieldName)
        {
            try
            {
                if (!item.Fields.ContainsField(fieldName)) return null;
                var value = Convert.ToString(item[fieldName]);
                if (string.IsNullOrWhiteSpace(value)) return null;
                return value.Length <= 4000 ? value : value.Substring(0, 4000);
            }
            catch { return null; }
        }

        private static object? ReadMember(object target, params string[] names)
        {
            foreach (var name in names)
            {
                try
                {
                    var type = target.GetType();
                    var property = type.GetProperty(name,
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
                    if (property != null) return property.GetValue(target);
                    var method = type.GetMethod("get_" + name,
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase);
                    if (method != null) return method.Invoke(target, null);
                }
                catch { }
            }
            return null;
        }

        private static string? ReadMemberText(object target, params string[] names)
        {
            var value = ReadMember(target, names);
            var text = value == null ? null : Convert.ToString(value);
            if (string.IsNullOrWhiteSpace(text)) return null;
            return text.Length <= 30 ? text : text.Substring(0, 30);
        }

        private static int? ReadMemberInt(object target, params string[] names)
        {
            var value = ReadMember(target, names);
            if (value == null) return null;
            if (value is TimeSpan span) return (int)Math.Round(span.TotalMinutes);
            try { return Convert.ToInt32(value); } catch { return null; }
        }

        private static bool IsLocal(Microsoft.SharePoint.Administration.SPServiceInstance instance)
        {
            try
            {
                var server = instance.Server;
                if (server == null) return true;
                return Eq(server.Name, Environment.MachineName) ||
                       Eq(server.Address, Environment.MachineName);
            }
            catch { return true; }
        }
#endif

        private static bool IsCritical(string value)
            => value.TrimStart().StartsWith("1", StringComparison.Ordinal) ||
               Contains(value, "Critical") || Contains(value, "Error") || Contains(value, "错误");

        private static bool IsWarning(string value)
            => value.TrimStart().StartsWith("2", StringComparison.Ordinal) ||
               Contains(value, "Warning") || Contains(value, "警告");

        private static bool IsSuccess(string value)
            => value.TrimStart().StartsWith("4", StringComparison.Ordinal) ||
               Contains(value, "Success") || Contains(value, "成功");

        private static bool Eq(string? left, string right)
            => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

        private static bool Contains(string? value, string term)
            => value != null && value.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
