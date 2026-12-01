using BorgStudio.Core.Backups;
using BorgStudio.Core.Borg;

namespace BorgStudio.Core.Progress;

/// <summary>
/// Leaves how far a run is in its marker, so the open app can show the progress of a backup the system's task scheduler
/// started – and hands everything on to <paramref name="inner"/>, if there is one.
/// </summary>
public sealed class RunMarkerReport(RunMarkers.Handle marker, IBackupRunReport? inner = null) : IBackupRunReport
{
    private readonly Lock _lock = new();
    private RunMarkerProgress _progress = new(BackupRunPhase.Backup, 0, 0, 0, null);

    public void Created(BorgCreateProgress progress)
    {
        lock (_lock)
        {
            _progress = _progress with
            {
                Phase = BackupRunPhase.Backup,
                OriginalSize = progress.OriginalSize,
                DeduplicatedSize = progress.DeduplicatedSize,
                Files = progress.Files,
                Path = string.IsNullOrEmpty(progress.Path) ? _progress.Path : progress.Path,
                PhaseFraction = null,
                PhaseExpected = null,
            };
            marker.Report(_progress);
        }
        inner?.Created(progress);
    }

    public void PhaseStarted(BackupRunPhase phase, TimeSpan? expected)
    {
        lock (_lock)
        {
            _progress = _progress with { Phase = phase, PhaseFraction = null, PhaseExpected = expected };
            marker.Report(_progress);
        }
        inner?.PhaseStarted(phase, expected);
    }

    public void PhaseProgress(double fraction)
    {
        lock (_lock)
        {
            _progress = _progress with { PhaseFraction = fraction };
            marker.Report(_progress);
        }
        inner?.PhaseProgress(fraction);
    }
}
