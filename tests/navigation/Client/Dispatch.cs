using SemanticProbe;
namespace SemanticProbe.Client;
public sealed class Dispatch
{
    public void Forward(IMessageSink sink)
    {
        sink.Deliver("route");
        new AuditLog().Deliver("audit");
    }
}
