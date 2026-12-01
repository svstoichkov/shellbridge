namespace Shellbridge;

static class Errors
{
    /// <summary>What went wrong, for the window: the innermost exception's message (the socket error under a WebSocket one, say).</summary>
    public static string Describe(Exception e)
    {
        while (e.InnerException is not null) e = e.InnerException;
        return e.Message;
    }
}
