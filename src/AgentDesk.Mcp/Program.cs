using AgentDesk.Mcp;

if (!(args.Length == 0 || (args.Length == 1 && args[0] is "--stdio" or "--mcp")))
{
    Console.Error.WriteLine("Usage: AgentDesk.Mcp [--stdio]");
    return args.Length == 1 && args[0] is "--help" or "-h" ? 0 : 2;
}
try
{
    using var broker = new DeskBroker(Environment.GetEnvironmentVariable("AGENTDESK_BROKER_URL"));
    await new StdioServer(new DeskTools(broker)).RunAsync();
    return 0;
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
catch (IOException)
{
    return 1;
}
