using System;

namespace Archive.Core.Scheduling
{
    /// <summary>
    /// 单轮护栏（PRD v3 R6）：限制单轮归档的文件数、总字节数与最长运行时长（0 = 不限）。
    /// 由 Agent 在每完成一个任务后检查，超限即停止本轮继续领取，避免"一次跑爆"。
    /// </summary>
    public sealed class RunBudget
    {
        public RunBudget(int maxFiles = 0, long maxBytes = 0, int maxMinutes = 0)
        {
            MaxFiles = maxFiles; MaxBytes = maxBytes; MaxMinutes = maxMinutes;
        }
        public int MaxFiles { get; }
        public long MaxBytes { get; }
        public int MaxMinutes { get; }

        public static RunBudget FromOptions(int maxFiles, long maxBytes, int maxMinutes)
            => new RunBudget(maxFiles, maxBytes, maxMinutes);

        /// <summary>是否已达上限（任一维度）。</summary>
        public bool IsExhausted(int filesDone, long bytesDone, DateTime startedUtc, DateTime nowUtc)
        {
            if (MaxFiles > 0 && filesDone >= MaxFiles) return true;
            if (MaxBytes > 0 && bytesDone >= MaxBytes) return true;
            if (MaxMinutes > 0 && (nowUtc - startedUtc).TotalMinutes >= MaxMinutes) return true;
            return false;
        }

        /// <summary>未达上限时返回 null，否则返回原因（用于日志/事件）。</summary>
        public string? Explain(int filesDone, long bytesDone, DateTime startedUtc, DateTime nowUtc)
        {
            if (MaxFiles > 0 && filesDone >= MaxFiles) return $"已达单轮文件数上限 {MaxFiles}";
            if (MaxBytes > 0 && bytesDone >= MaxBytes) return $"已达单轮容量上限 {MaxBytes} 字节";
            if (MaxMinutes > 0 && (nowUtc - startedUtc).TotalMinutes >= MaxMinutes) return $"已达单轮时长上限 {MaxMinutes} 分钟";
            return null;
        }
    }
}
