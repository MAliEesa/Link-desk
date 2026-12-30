using System.Drawing;

namespace LinkDesk.Core;

/// <summary>
/// Detects when the cursor reaches the configured screen edge (based on MachineLayout)
/// and triggers a focus hand-off to or from the remote machine, with cooldown hysteresis
/// to prevent rapid back-and-forth bouncing.
/// </summary>
public sealed class EdgeDetector
{
    private const int EdgeThresholdPx = 2;
    private static readonly TimeSpan SwitchCooldown = TimeSpan.FromMilliseconds(250);

    private readonly MachineLayout _layout;
    private DateTime _lastSwitchUtc = DateTime.MinValue;

    public EdgeDetector(MachineLayout layout)
    {
        _layout = layout;
    }

    /// <summary>
    /// Checks whether a local cursor position (x, y) should hand off control to the remote machine.
    /// Returns the normalized entry coordinates (nx, ny) on the remote screen if triggered.
    /// </summary>
    public bool TryDetectLocalToRemoteHandoff(int x, int y, out double remoteEntryNx, out double remoteEntryNy)
    {
        remoteEntryNx = 0.5;
        remoteEntryNy = 0.5;

        if (DateTime.UtcNow - _lastSwitchUtc < SwitchCooldown)
        {
            return false;
        }

        _layout.RefreshLocalBounds();
        Rectangle b = _layout.LocalVirtualBounds;
        var (nx, ny) = _layout.NormalizeLocalPoint(x, y);

        bool triggered = _layout.RemotePosition switch
        {
            RelativePosition.Right => x >= b.Right - 1 - EdgeThresholdPx,
            RelativePosition.Left => x <= b.Left + EdgeThresholdPx,
            RelativePosition.Bottom => y >= b.Bottom - 1 - EdgeThresholdPx,
            RelativePosition.Top => y <= b.Top + EdgeThresholdPx,
            _ => false
        };

        if (!triggered) return false;

        _lastSwitchUtc = DateTime.UtcNow;

        // Map exit edge onto the opposite entry edge on the remote screen
        (remoteEntryNx, remoteEntryNy) = _layout.RemotePosition switch
        {
            RelativePosition.Right => (0.015, ny),
            RelativePosition.Left => (0.985, ny),
            RelativePosition.Bottom => (nx, 0.015),
            RelativePosition.Top => (nx, 0.985),
            _ => (0.5, 0.5)
        };

        return true;
    }

    /// <summary>
    /// Checks whether a virtual remote cursor (normalized [0..1]) has crossed back across the return edge
    /// to return control to the local machine.
    /// </summary>
    public bool TryDetectRemoteToLocalReturn(double remoteNx, double remoteNy, out double localEntryNx, out double localEntryNy)
    {
        localEntryNx = 0.5;
        localEntryNy = 0.5;

        if (DateTime.UtcNow - _lastSwitchUtc < SwitchCooldown)
        {
            return false;
        }

        bool triggered = _layout.RemotePosition switch
        {
            RelativePosition.Right => remoteNx <= 0.002,
            RelativePosition.Left => remoteNx >= 0.998,
            RelativePosition.Bottom => remoteNy <= 0.002,
            RelativePosition.Top => remoteNy >= 0.998,
            _ => false
        };

        if (!triggered) return false;

        _lastSwitchUtc = DateTime.UtcNow;

        (localEntryNx, localEntryNy) = _layout.RemotePosition switch
        {
            RelativePosition.Right => (0.985, remoteNy),
            RelativePosition.Left => (0.015, remoteNy),
            RelativePosition.Bottom => (remoteNx, 0.985),
            RelativePosition.Top => (remoteNx, 0.015),
            _ => (0.5, 0.5)
        };

        return true;
    }

    public void MarkManualSwitch()
    {
        _lastSwitchUtc = DateTime.UtcNow;
    }
}
