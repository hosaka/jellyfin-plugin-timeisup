using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.TimeIsUp.Api;

/// <summary>
/// A device name and who is signed in on it, for picking shared devices.
/// </summary>
public class DeviceSummary
{
    /// <summary>
    /// Gets or sets the device name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the apps signed in on the device.
    /// </summary>
    public IReadOnlyList<string> Apps { get; set; } = [];

    /// <summary>
    /// Gets or sets the users signed in on the device.
    /// </summary>
    public IReadOnlyList<string> Users { get; set; } = [];

    /// <summary>
    /// Gets or sets when the device was last used, in UTC.
    /// </summary>
    public DateTime LastActivity { get; set; }
}
