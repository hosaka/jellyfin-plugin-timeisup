using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Entities.Security;
using Jellyfin.Plugin.TimeIsUp.Api;
using Jellyfin.Plugin.TimeIsUp.Configuration;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Activity;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TimeIsUp;

/// <summary>
/// Signs users without a limit out of shared devices, so that switching to their profile there needs their password or Quick Connect.
/// </summary>
public sealed partial class SharedDeviceGuard : BackgroundService
{
    private static readonly TimeSpan _tick = TimeSpan.FromSeconds(5);

    private readonly ISessionManager _sessionManager;
    private readonly IDeviceManager _deviceManager;
    private readonly IUserManager _userManager;
    private readonly IActivityManager _activityManager;
    private readonly ILogger<SharedDeviceGuard> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SharedDeviceGuard"/> class.
    /// </summary>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="deviceManager">Instance of the <see cref="IDeviceManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="activityManager">Instance of the <see cref="IActivityManager"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{SharedDeviceGuard}"/> interface.</param>
    public SharedDeviceGuard(
        ISessionManager sessionManager,
        IDeviceManager deviceManager,
        IUserManager userManager,
        IActivityManager activityManager,
        ILogger<SharedDeviceGuard> logger)
    {
        _sessionManager = sessionManager;
        _deviceManager = deviceManager;
        _userManager = userManager;
        _activityManager = activityManager;
        _logger = logger;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Lists the devices a user with a limit is signed in on, and the devices already shared.
    /// </summary>
    /// <returns>One entry per device name, most recently used first.</returns>
    public IReadOnlyList<DeviceSummary> GetDevices()
    {
        var config = Config;
        var devices = _deviceManager.GetDevices(new DeviceQuery()).Items
            .GroupBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
            .Where(g => config.IsShared(g.Key) || g.Any(d => config.GetLimit(d.UserId) is not null))
            .Select(g => new DeviceSummary
            {
                Name = g.Key,
                Apps = g.Select(d => d.AppName).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList(),
                Users = g.Select(d => UserName(d.UserId)).Distinct().Order(StringComparer.OrdinalIgnoreCase).ToList(),
                LastActivity = DateTime.SpecifyKind(g.Max(d => d.DateLastActivity), DateTimeKind.Utc)
            })
            .OrderByDescending(d => d.LastActivity)
            .ToList();

        // A shared device nobody is signed in on any more stays listed, so saving the page keeps it shared.
        devices.AddRange(config.SharedDevices
            .Where(name => !devices.Exists(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)))
            .Select(name => new DeviceSummary { Name = name }));
        return devices;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_tick);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await CheckAsync().ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A failed check must not stop the loop
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogCheckFailed(ex);
            }
        }
    }

    private static DateTime? LastDailySignOut(int hour)
    {
        if (hour is < 0 or > 23)
        {
            return null;
        }

        var now = DateTime.Now;
        var today = now.Date.AddHours(hour);
        return (today > now ? today.AddDays(-1) : today).ToUniversalTime();
    }

    private static bool SameDevice(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string? WhySignOut(PluginConfiguration config, Device login, List<SessionInfo> own, List<SessionInfo> limited, DateTime? dailySignOut, string userName)
    {
        // Signing in takes a password or Quick Connect, so a login that is older than the last time a limited
        // user was active on the device could be in anyone's hands.
        var kid = limited.Where(s => s.LastActivityDate > login.DateCreated).MaxBy(s => s.LastActivityDate);
        if (kid is not null)
        {
            return $"used by {kid.UserName} after {userName} signed in";
        }

        if (own.Exists(s => s.NowPlayingItem is not null && TimeKeeper.IsFresh(s)))
        {
            return null;
        }

        if (dailySignOut is { } at && login.DateCreated < at)
        {
            return string.Create(CultureInfo.InvariantCulture, $"daily sign-out at {config.SignOutHour:00}:00");
        }

        var lastActive = own.Select(s => s.LastActivityDate).Append(login.DateLastActivity).Max();
        if (config.SignOutIdleMinutes > 0 && DateTime.UtcNow - lastActive > TimeSpan.FromMinutes(config.SignOutIdleMinutes))
        {
            return $"idle for {TimeKeeper.Minutes(config.SignOutIdleMinutes * 60)}";
        }

        return null;
    }

    private async Task CheckAsync()
    {
        var config = Config;
        if (!config.Enabled || config.SharedDevices.Length == 0)
        {
            return;
        }

        var dailySignOut = LastDailySignOut(config.SignOutHour);
        var sessions = _sessionManager.Sessions.Where(s => config.IsShared(s.DeviceName)).ToList();
        var logins = _deviceManager.GetDevices(new DeviceQuery()).Items
            .Where(d => config.IsShared(d.DeviceName) && config.GetLimit(d.UserId) is null)
            .ToList();

        var signedOut = new List<Device>();
        foreach (var login in logins)
        {
            var userName = UserName(login.UserId);
            var onDevice = sessions.Where(s => SameDevice(s.DeviceName, login.DeviceName)).ToList();
            var own = onDevice.Where(s => s.UserId.Equals(login.UserId)).ToList();
            var limited = onDevice.Where(s => config.GetLimit(s.UserId) is not null).ToList();
            var reason = WhySignOut(config, login, own, limited, dailySignOut, userName);
            if (reason is null)
            {
                continue;
            }

            await SignOutAsync(login, userName, reason).ConfigureAwait(false);
            signedOut.Add(login);
            if (!logins.Except(signedOut).Any(d => d.UserId.Equals(login.UserId) && SameDevice(d.DeviceName, login.DeviceName)))
            {
                await EndSessionsAsync(own).ConfigureAwait(false);
            }
        }
    }

    private async Task SignOutAsync(Device login, string userName, string reason)
    {
        LogSigningOut(userName, login.DeviceName, login.AppName, reason);

        // Deleting the device revokes its access token. ISessionManager.Logout does the same but writes the token to the log.
        await _deviceManager.DeleteDevice(login).ConfigureAwait(false);

        try
        {
            await _activityManager.CreateAsync(new ActivityLog($"{userName} was signed out of {login.DeviceName}", "TimeIsUp", login.UserId)
            {
                ShortOverview = char.ToUpperInvariant(reason[0]) + reason[1..],
                LogSeverity = LogLevel.Information
            }).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The activity log is informational
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogActivityFailed(ex);
        }
    }

    // The sessions would otherwise linger in the dashboard, and anything still playing on them keeps going.
    private async Task EndSessionsAsync(List<SessionInfo> sessions)
    {
        foreach (var session in sessions)
        {
            if (session.NowPlayingItem is not null)
            {
                try
                {
                    await _sessionManager.SendPlaystateCommand(null, session.Id, new PlaystateRequest { Command = PlaystateCommand.Stop }, CancellationToken.None).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // A client that can't be reached must not stop the other sign-outs
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    LogStopFailed(ex, session.DeviceName);
                }
            }

            await _sessionManager.ReportSessionEnded(session.Id).ConfigureAwait(false);
        }
    }

    private string UserName(Guid userId) => _userManager.GetUserById(userId)?.Username ?? userId.ToString("N", CultureInfo.InvariantCulture);

    [LoggerMessage(Level = LogLevel.Information, Message = "Signing out {User} on {Device} ({App}): {Reason}")]
    private partial void LogSigningOut(string user, string device, string app, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not stop playback on {Device}")]
    private partial void LogStopFailed(Exception ex, string device);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not write to the activity log")]
    private partial void LogActivityFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Checking shared devices failed")]
    private partial void LogCheckFailed(Exception ex);
}
