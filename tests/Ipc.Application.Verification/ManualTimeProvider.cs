internal sealed class ManualTimeProvider : TimeProvider
{
    public DateTimeOffset Utc = DateTimeOffset.UtcNow;
    long ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override DateTimeOffset GetUtcNow() => Utc;
    public override long GetTimestamp() => Interlocked.Read(ref ticks);
    public void Elapse(TimeSpan elapsed) => Interlocked.Add(ref ticks, elapsed.Ticks);
}
