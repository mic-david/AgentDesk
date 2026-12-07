using Microsoft.Extensions.Logging;

namespace AgentDesk.Broker;

internal sealed class BackgroundLog(string file) : ILoggerProvider
{
    private readonly object sync=new();
    public ILogger CreateLogger(string categoryName)=>new Sink(this,categoryName);
    public void Dispose(){}
    internal void Write(string text)
    {
        lock(sync)
        {
            try{Directory.CreateDirectory(Path.GetDirectoryName(file)!);File.AppendAllText(file,DateTimeOffset.Now.ToString("o")+" "+text+Environment.NewLine);}
            catch{ /* Reporting must not change a workstation's control state. */ }
        }
    }
    private sealed class Sink(BackgroundLog owner,string category):ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState:notnull=>null;
        public bool IsEnabled(LogLevel level)=>level>=LogLevel.Warning;
        public void Log<TState>(LogLevel level,EventId id,TState state,Exception? error,Func<TState,Exception?,string> format)
        {if(IsEnabled(level))owner.Write($"{level} {category}: {format(state,error)}"+(error==null?"":Environment.NewLine+error));}
    }
}
