using System.Runtime.Versioning;
using System.ServiceProcess;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Orinasako.Pulse.Service;

public sealed class PulseSessionEvents
{
    public event Action? Available;

    internal void Raise() => Available?.Invoke();
}

[SupportedOSPlatform("windows")]
internal sealed class PulseServiceLifetime : WindowsServiceLifetime
{
    private readonly PulseSessionEvents _sessions;

    public PulseServiceLifetime(IHostEnvironment environment, IHostApplicationLifetime applicationLifetime,
        ILoggerFactory loggerFactory, IOptions<HostOptions> hostOptions,
        IOptions<WindowsServiceLifetimeOptions> serviceOptions, PulseSessionEvents sessions)
        : base(environment, applicationLifetime, loggerFactory, hostOptions, serviceOptions)
    {
        _sessions = sessions;
        CanHandleSessionChangeEvent = true;
    }

    protected override void OnSessionChange(SessionChangeDescription changeDescription)
    {
        if (changeDescription.Reason is SessionChangeReason.SessionLogon or SessionChangeReason.ConsoleConnect or
            SessionChangeReason.RemoteConnect or SessionChangeReason.SessionUnlock)
            _sessions.Raise();
        base.OnSessionChange(changeDescription);
    }
}
