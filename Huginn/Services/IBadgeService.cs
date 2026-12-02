using System;
using Huginn.Models;

namespace Huginn.Services;

/// <summary>
/// Renders a numeric badge on the app's taskbar/dock icon.
/// </summary>
public interface IBadgeService : IDisposable
{
    /// <summary>
    /// Initialize with the platform-native window handle.
    /// Windows: IntPtr (HWND). macOS: not needed (pass IntPtr.Zero).
    /// </summary>
    bool Initialize(IntPtr nativeHandle);

    /// <param name="count">Items waiting on the user, shown as a number. Zero shows none.</param>
    /// <param name="level">
    /// How the shipped app is doing. Red and amber color the badge even with nothing counted, so
    /// a release going bad is visible on the taskbar without opening the window.
    /// </param>
    void SetBadge(int count, HealthLevel level = HealthLevel.Green);
}
