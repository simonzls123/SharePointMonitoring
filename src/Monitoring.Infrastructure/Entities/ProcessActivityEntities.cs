using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Monitoring.Infrastructure.Entities;

[Table("process_activity_latest")]
public class ProcessActivityLatest
{
    [Key, DatabaseGenerated(DatabaseGeneratedOption.None)] public long ServerId { get; set; }
    public DateTime ObservedUtc { get; set; }
    public DateTime ReceivedUtc { get; set; }
    [MaxLength(32)] public string InstanceId { get; set; } = "";
    public long Sequence { get; set; }
    public string Payload { get; set; } = "{}";
}

[Table("process_activity_history"), PrimaryKey(nameof(ServerId), nameof(BucketUtc))]
public class ProcessActivityHistory
{
    public long ServerId { get; set; }
    public DateTime BucketUtc { get; set; }
    public DateTime ObservedUtc { get; set; }
    public string Payload { get; set; } = "{}";
}

[Table("process_activity_request")]
public class ProcessActivityRequest
{
    [Key] public Guid Id { get; set; }
    public long ServerId { get; set; }
    public int ProcessId { get; set; }
    public long StartUtcTicks { get; set; }
    [MaxLength(10)] public string Mode { get; set; } = "Auto";
    [MaxLength(20)] public string Status { get; set; } = "Queued";
    public DateTime CreatedUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }
    [MaxLength(256)] public string RequestedBy { get; set; } = "";
    public Guid? LeaseId { get; set; }
    public DateTime? ClaimedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
    public Guid? SessionId { get; set; }
}

[Table("process_activity_result")]
public class ProcessActivityResult
{
    [Key] public Guid SessionId { get; set; }
    public long ServerId { get; set; }
    public int ProcessId { get; set; }
    public long StartUtcTicks { get; set; }
    [MaxLength(10)] public string Mode { get; set; } = "Auto";
    public DateTime StartedUtc { get; set; }
    public DateTime CompletedUtc { get; set; }
    public DateTime ReceivedUtc { get; set; }
    public Guid? RequestId { get; set; }
    [MaxLength(80)] public string Status { get; set; } = "";
    public string Payload { get; set; } = "{}";
}
