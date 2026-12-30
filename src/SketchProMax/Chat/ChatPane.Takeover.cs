namespace SketchProMax.Chat;

/// <summary>
/// Take over and Hand back on a job's card (the owner, 30 Dec 2026: pause one worker, do that part yourself, then hand it
/// back). Take over pauses only that job: it stops as soon as its current step in Revit is done (never in the middle of a
/// change), nothing sends it on meanwhile, and the other jobs keep working. While it is the user's, what they change by hand
/// in Revit is kept (Chat.HandEdits; the other jobs' changes left out). Hand back opens the job again with that list first:
/// it reads those elements back, keeps them as they are and carries on with what is left, in the same session.
/// </summary>
internal sealed partial class ChatPane
{
    /// <summary>Take over on a job's card or in its view.</summary>
    private void TakeOverJob(int number)
    {
        if (_board is not { } board || board.Find(number) is not { } job) return;
        var now = DateTime.UtcNow;
        var queued = board.TakeOver(number, now);
        if (queued is null)
        {
            Status($"Job {number} can't be taken over now (it isn't working, or it is a check of another job's work).", spin: false);
            return;
        }
        JobPause.Hold(job.Key);
        HandEdits.Start(job.Key, now);
        // Nothing of its own in Revit right now: it stops at once; otherwise the tick stops it once its step is done.
        if (queued == false && _runs.TryGetValue(job.Key, out var run) && !JobPause.Calling(job.Key) && !App.RevitWorking) SetAsideTakenOver(run, now);
        var who = CrewWorker(job) is { Length: > 0 } name ? $"{name}'s job {number}" : $"Job {number}";
        var text = $"{who} is yours: it stops as soon as its current step in Revit is done, and the other jobs keep working. " +
                   "Do that part in Revit, then press Hand back on its card: it reads what you changed and carries on from there.";
        Note(text);
        Status(text, spin: false);
        Tools.ActivityLog.Note("job_taken_over", $"job {number}");
        ShowJobCard(number);
        RefreshJobView();
        ShowSwitcher();
        Save();
    }

    /// <summary>Hand back on a job's card or in its view.</summary>
    private void HandBackJob(int number)
    {
        if (_board is not { } board || board.Find(number) is not { } job) return;
        var now = DateTime.UtcNow;
        if (!JobBoard.TakenOver(job))
        {
            // Pressed before it had stopped: it simply carries on.
            if (!JobPause.Release(job.Key)) return;
            HandEdits.Drop(job.Key);
            Note($"Job {number} carries on: you gave it back before it had stopped.");
            ShowJobCard(number);
            RefreshJobView();
            ShowSwitcher();
            return;
        }
        var from = HandEdits.Since(job.Key) ?? (job.PausedAt == default ? now : job.PausedAt);
        var changes = HandEdits.Take(job.Key);
        JobPause.Release(job.Key);
        if (!board.HandBack(number, HandEdits.HandBackMessage(changes, from, now), now)) return;
        var said = changes switch
        {
            null => "it reads back the model first (what you changed couldn't be listed after a restart)",
            "" => "you changed nothing in the model, so it carries on from where it was",
            _ => "it reads what you changed first, keeps it, and does only what is left",
        };
        var text = $"Job {number} is back at work: {said}.";
        Note(text);
        Status(text, spin: false);
        Tools.ActivityLog.Note("job_handed_back", $"job {number}: " + (changes is null ? "changes unknown" : changes.Length == 0 ? "no changes" : JobBoard.OneLine(changes, 300)));
        JobsChanged();
        PumpJobs();
        ShowJobCard(number);
        RefreshJobView();
        ShowSwitcher();
        Save();
    }

    /// <summary>A taken-over job's run ends (its process is ended, its session kept) and it waits for Hand back.</summary>
    private void SetAsideTakenOver(JobRun run, DateTime now)
    {
        EndRun(run, kill: true);
        JobPause.TookRefusal(run.Job.Key); // set aside here: its refusal is spent
        _board?.Pause(run.Job.Number, now, JobPause.ForTakeover);
        ShowJobCard(run.Job.Number);
    }

    /// <summary>
    /// Every second (with Pause all's tick): a taken-over job with nothing in Revit (no call of its own, nothing running or
    /// queued in Revit) is set aside; the other jobs are left alone.
    /// </summary>
    private void TakeoverTick()
    {
        if (JobPause.HeldKeys().Count == 0) return;
        var now = DateTime.UtcNow;
        var ended = false;
        foreach (var s in Sessions.ToList())
            In(s, () =>
            {
                foreach (var run in _runs.Values.ToList())
                {
                    if (!JobPause.IsHeld(run.Job.Key) || JobPause.Calling(run.Job.Key) || App.RevitWorking) continue;
                    SetAsideTakenOver(run, now);
                    ended = true;
                }
            });
        if (ended) Save();
    }

    /// <summary>Stop on a job the user had taken over (or was taking over): it isn't theirs any more.</summary>
    private static void TakeoverEnded(ChatJob job)
    {
        JobPause.Release(job.Key);
        HandEdits.Drop(job.Key);
    }
}
