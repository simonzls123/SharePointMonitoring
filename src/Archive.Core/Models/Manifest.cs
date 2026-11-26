using System.Text.Json;
using System.Text.Json.Serialization;

namespace Archive.Core.Models;

/// <summary>
/// 归档清单。对应设计文档 29.7。与二进制文件一起保存，Monitoring DB 保留关键索引。
/// </summary>
public sealed class Manifest
{
    [JsonPropertyName("archiveId")] public string ArchiveId { get; set; } = string.Empty;
    [JsonPropertyName("farmId")] public string? FarmId { get; set; }
    [JsonPropertyName("siteUrl")] public string? SiteUrl { get; set; }
    [JsonPropertyName("webId")] public Guid WebId { get; set; }
    [JsonPropertyName("listId")] public Guid ListId { get; set; }
    [JsonPropertyName("itemId")] public int ItemId { get; set; }
    [JsonPropertyName("fileUniqueId")] public Guid FileUniqueId { get; set; }
    [JsonPropertyName("originalServerRelativeUrl")] public string? OriginalServerRelativeUrl { get; set; }
    [JsonPropertyName("fileName")] public string? FileName { get; set; }
    [JsonPropertyName("contentType")] public string? ContentType { get; set; }
    [JsonPropertyName("created")] public DateTime Created { get; set; }
    [JsonPropertyName("modified")] public DateTime Modified { get; set; }
    [JsonPropertyName("author")] public string? Author { get; set; }
    [JsonPropertyName("editor")] public string? Editor { get; set; }
    [JsonPropertyName("length")] public long Length { get; set; }
    [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
    [JsonPropertyName("storagePath")] public string? StoragePath { get; set; }
    [JsonPropertyName("metadataPath")] public string? MetadataPath { get; set; }
    [JsonPropertyName("shortcutUrl")] public string? ShortcutUrl { get; set; }
    [JsonPropertyName("sourceDeletedAt")] public DateTime? SourceDeletedAt { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "Archived";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static Manifest? FromJson(string json) => JsonSerializer.Deserialize<Manifest>(json, Options);

    public static Manifest FromFileInfo(string archiveId, string farmId, SharePointFileInfo file) => new()
    {
        ArchiveId = archiveId,
        FarmId = farmId,
        SiteUrl = file.SiteUrl,
        WebId = file.WebId,
        ListId = file.ListId,
        ItemId = file.ItemId,
        FileUniqueId = file.FileUniqueId,
        OriginalServerRelativeUrl = file.ServerRelativeUrl,
        FileName = file.FileName,
        ContentType = file.ContentType,
        Created = file.CreatedUtc,
        Modified = file.ModifiedUtc,
        Author = file.Author,
        Editor = file.Editor,
        Length = file.Length,
        Status = "Archived"
    };
}
