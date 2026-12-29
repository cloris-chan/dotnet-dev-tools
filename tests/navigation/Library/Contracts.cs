namespace SemanticProbe;
public interface IMessageSink
{
    void Deliver(string message);
}
public sealed class ConsoleSink : IMessageSink
{
    public void Deliver(string message) { }
}
public sealed class AuditLog
{
    public void Deliver(string message) { }
}
