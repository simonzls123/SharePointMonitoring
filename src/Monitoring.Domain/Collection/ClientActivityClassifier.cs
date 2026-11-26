using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;

namespace Monitoring.Domain.Collection;

/// <summary>根据 IIS 可见的 HTTP 方法、端点和 User-Agent 推断客户端类型。</summary>
public static class ClientActivityClassifier
{
    private static readonly HashSet<string> WebDavMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "PROPFIND", "PROPPATCH", "MKCOL", "LOCK", "UNLOCK", "MOVE", "COPY", "PUT", "DELETE"
    };

    public static ClientActivityClassification Classify(IisLogRecord record)
    {
        var method = record.Method ?? string.Empty;
        var ua = (record.UserAgent ?? string.Empty).Replace('+', ' ').ToLowerInvariant();
        var uri = (record.UriStem ?? string.Empty).ToLowerInvariant();
        var methodIsWebDav = WebDavMethods.Contains(method);

        if (ContainsAny(ua, "onedrive", "groove.exe"))
            return new("OneDrive", "High", methodIsWebDav, true);

        if (ContainsAny(ua, "pnp powershell", "pnp.powershell", "sharepointpnppowershell"))
            return new("PnPPowerShell", "High", methodIsWebDav, true);

        if (ContainsAny(ua, "powershell", "microsoft winrm client"))
            return new("PowerShell", "High", methodIsWebDav, true);

        if (ContainsAny(ua, "davclnt", "microsoft-webdav-miniredir", "webdav") || methodIsWebDav)
        {
            var family = ContainsAny(ua, "davclnt", "microsoft-webdav-miniredir")
                ? "WindowsWebDav"
                : "WebDav";
            return new(family, methodIsWebDav ? "High" : "Medium", true, false);
        }

        if (ContainsAny(ua, "microsoft office", "ms-office", "msword", "excel", "powerpoint", "onenote", "office protocol discovery"))
            return new("MicrosoftOffice", "High", false, false);

        if (uri.Contains("client.svc", StringComparison.Ordinal) || ContainsAny(ua, "sharepoint client", "csom"))
            return new("CSOM", "Medium", false, true);

        if (ContainsAny(ua, "curl/", "wget/", "python-requests", "python/", "postmanruntime", "insomnia/", "httpclient", "go-http-client"))
            return new("ScriptClient", "High", false, true);

        if (ContainsAny(ua, "mozilla/", "chrome/", "edg/", "firefox/", "safari/"))
            return new("Browser", "High", false, false);

        return new("Unknown", string.IsNullOrWhiteSpace(ua) ? "Low" : "Medium", methodIsWebDav, false);
    }

    /// <summary>将每条请求归入便于统计和告警的动作组。</summary>
    public static string ResolveActionGroup(IisLogRecord record, ClientActivityClassification client)
    {
        var method = (record.Method ?? string.Empty).ToUpperInvariant();
        var action = record.Action ?? string.Empty;
        var requestType = record.Classification?.Type ?? RequestType.Other;

        if (client.IsWebDav)
        {
            return method is "PUT" or "DELETE" or "MOVE" or "COPY" or "LOCK" or "UNLOCK" or "PROPPATCH" or "MKCOL"
                ? "WebDavWrite"
                : "WebDavRead";
        }

        if (action is "Upload" or "Delete" or "MoveCopy" or "Lock" or "ApiWrite" or "PagePostback")
            return requestType is RequestType.RestApi or RequestType.CsomApi or RequestType.SoapService
                ? "ApiWrite"
                : "ContentWrite";

        if (requestType is RequestType.RestApi or RequestType.CsomApi or RequestType.SoapService)
            return "ApiRead";
        if (requestType == RequestType.Page) return "Page";
        if (requestType == RequestType.Document) return "Document";
        if (requestType == RequestType.Static) return "Static";
        if (requestType == RequestType.Search) return "Search";
        return "Other";
    }

    private static bool ContainsAny(string value, params string[] tokens)
        => tokens.Any(value.Contains);
}

public readonly record struct ClientActivityClassification(
    string Family,
    string Confidence,
    bool IsWebDav,
    bool IsAutomation);
