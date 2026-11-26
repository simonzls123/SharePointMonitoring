using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Monitoring.Infrastructure.Entities;

/// <summary>metric_baseline 表：同时段基线（设计文档 21.1）。</summary>
[Table("metric_baseline")]
public class MetricBaseline
{
    [Key] public long Id { get; set; }
    public DateTime CalculatedAt { get; set; }
    [MaxLength(100)] public string MetricName { get; set; } = string.Empty;
    [MaxLength(200)] public string Scope { get; set; } = string.Empty; // e.g. "Site:42", "DB:WSS_Content_01"
    public int DayOfWeek { get; set; }
    public int Hour { get; set; }
    [Precision(18, 4)] public decimal Median { get; set; }
    [Precision(18, 4)] public decimal P95 { get; set; }
    public int SampleCount { get; set; }
}
