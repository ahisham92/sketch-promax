using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SketchProMax.Chat;

/// <summary>One run of a routine, as its history lists it.</summary>
internal sealed class RoutineRun
{
    /// <summary>When it started (UTC), and the scheduled time it covered (local), later when it was caught up.</summary>
    public DateTime Started { get; set; }
    public DateTime Due { get; set; }
    /// <summary>It ran after its time, because Revit (or the PC) was off or busy then.</summary>
    public bool CatchUp { get; set; }
    /// <summary>running, done, failed or stopped (as its job ended).</summary>
    public string State { get; set; } = JobBoard.Running;
    public string Summary { get; set; } = "";
    public DateTime Ended { get; set; }
    /// <summary>The chat and job it ran as, to open it.</summary>
    public string ChatId { get; set; } = "";
    public string ChatTitle { get; set; } = "";
    public int Job { get; set; }
    /// <summary>The model it ran on.</summary>
    public string Model { get; set; } = "";
    /// <summary>It ended with a problem that wasn't the routine's own (the network, the sign-in, the plan's limit, Revit or the model closed): it doesn't count towards turning the routine off.</summary>
    public bool NotItsFault { get; set; }
}

/// <summary>
/// A scheduled routine: work the crew does by itself at a set time (a nightly model check, a BIM-ready audit), as a job
/// of a chat With coordinator, with a history of its runs.
/// </summary>
internal sealed class Routine
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>What to do, as it goes to the job.</summary>
    public string Task { get; set; } = "";
    /// <summary>The time of day it runs, local, "HH:mm".</summary>
    public string Time { get; set; } = "02:00";
    /// <summary>The days it runs (DayOfWeek numbers, Sunday 0); empty: every day.</summary>
    public List<int> Days { get; set; } = [];
    /// <summary>Runs only on the model with this title (the file name without .rvt); "": whichever model is open.</summary>
    public string Model { get; set; } = "";
    public bool On { get; set; } = true;
    public DateTime Created { get; set; }
    /// <summary>The latest scheduled time (local) it ran for: an earlier time is never run again.</summary>
    public DateTime LastDue { get; set; }
    /// <summary>Its runs, latest first, at most <see cref="Routines.MaxRuns"/>.</summary>
    public List<RoutineRun> Runs { get; set; } = [];
    /// <summary>Runs in a row that ended with a problem of its own (<see cref="Routines.FailLimit"/> turns it off); a run that is done starts it at 0 again.</summary>
    public int Failures { get; set; }
    /// <summary>Why it turned itself off after <see cref="Routines.FailLimit"/> failed runs in a row; "" when it didn't (switching it On clears it).</summary>
    public string TurnedOff { get; set; } = "";
    public DateTime TurnedOffAt { get; set; }
}

/// <summary>
/// The routines and their rules (no WPF or Revit: the unit tests compile this file): when one is due, catching up a run
/// missed while the PC or Revit was off (once, at the next chance, never one per missed day), the schedule in words, the
/// ready-made ones, and the file they are kept in (routines.json in the chat folder).
/// </summary>
internal static class Routines
{
    public const int MaxRuns = 30;

    /// <summary>Runs in a row that end with a problem of the routine's own before it turns itself off and says so.</summary>
    public const int FailLimit = 3;

    /// <summary>A run more than this late is a catch-up (it says so).</summary>
    public static readonly TimeSpan Late = TimeSpan.FromMinutes(15);

    /// <summary>Ready-made routines the window offers (name, what to do, time).</summary>
    public static readonly (string Name, string Task, string Time)[] Presets =
    [
        ("Nightly model check", "Run a model check of the open model: warnings, duplicates, unplaced or unused elements, missing parameters and anything " +
            "else Sketch ProMax's model check tools report. Don't change the model. Report what you found, worst first, with counts and how to fix each.", "02:00"),
        ("BIM-ready audit", "Audit the open model for BIM readiness: check it against the pre-submission checklist and the BIM-ready rules (naming, " +
            "levels, scope boxes, view templates, parameters, LOI data). Don't change the model. Report what fails, worst first, and what would fix it.", "03:00"),
    ];

    public static string File(string folder) => Path.Combine(folder, "routines.json");

    private static readonly object Lock = new();

    public static List<Routine> Load(string folder)
    {
        lock (Lock)
        {
            try
            {
                var file = File(folder);
                return System.IO.File.Exists(file) ? JsonSerializer.Deserialize<List<Routine>>(System.IO.File.ReadAllText(file)) ?? [] : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
        }
    }

    public static void Save(string folder, List<Routine> routines)
    {
        lock (Lock)
        {
            Directory.CreateDirectory(folder);
            var file = File(folder);
            var temp = file + ".tmp";
            System.IO.File.WriteAllText(temp, JsonSerializer.Serialize(routines, new JsonSerializerOptions { WriteIndented = true }));
            if (System.IO.File.Exists(file)) System.IO.File.Replace(temp, file, null);
            else System.IO.File.Move(temp, file);
        }
    }

    /// <summary>"HH:mm" as hours and minutes; null when it isn't a time of day.</summary>
    public static TimeSpan? ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return TimeSpan.TryParseExact(text.Trim(), [@"h\:mm", @"hh\:mm"], CultureInfo.InvariantCulture, out var t) && t < TimeSpan.FromDays(1) ? t : null;
    }

    /// <summary>The latest scheduled time (local) at or before <paramref name="now"/> (local); null when it has none in the last 8 days.</summary>
    public static DateTime? LastScheduled(Routine routine, DateTime now)
    {
        if (ParseTime(routine.Time) is not { } time) return null;
        for (var back = 0; back <= 8; back++)
        {
            var day = now.Date.AddDays(-back);
            var at = day + time;
            if (at > now) continue;
            if (routine.Days.Count == 0 || routine.Days.Contains((int)day.DayOfWeek)) return at;
        }
        return null;
    }

    /// <summary>
    /// The scheduled time a routine should run for now (local), or null: it is on, its latest time has passed, it didn't
    /// run for that time yet, and the routine existed then. A run missed while Revit was off is caught up once.
    /// </summary>
    public static DateTime? Due(Routine routine, DateTime now)
    {
        if (!routine.On || LastScheduled(routine, now) is not { } at) return null;
        return at > routine.LastDue && at >= routine.Created ? at : null;
    }

    /// <summary>When it runs next (local), after <paramref name="now"/>; null without a valid time or day.</summary>
    public static DateTime? Next(Routine routine, DateTime now)
    {
        if (ParseTime(routine.Time) is not { } time) return null;
        for (var ahead = 0; ahead <= 8; ahead++)
        {
            var day = now.Date.AddDays(ahead);
            var at = day + time;
            if (at <= now) continue;
            if (routine.Days.Count == 0 || routine.Days.Contains((int)day.DayOfWeek)) return at;
        }
        return null;
    }

    /// <summary>"Every day at 02:00", "Weekdays at 02:00", "Mon, Thu at 02:00".</summary>
    public static string Schedule(Routine routine)
    {
        var days = routine.Days.Distinct().OrderBy(d => (d + 6) % 7).ToList();
        var when = days.Count is 0 or 7 ? "Every day"
            : days.SequenceEqual([1, 2, 3, 4, 5]) ? "Weekdays"
            : days.SequenceEqual([6, 0]) ? "Weekends"
            : string.Join(", ", days.Select(d => CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName((DayOfWeek)d)));
        return $"{when} at {routine.Time}" + (routine.Model.Length > 0 ? $", on {routine.Model}" : "");
    }

    /// <summary>The task as the routine's job gets it: what to do, and that nobody may be there to answer.</summary>
    public static string JobTask(Routine routine, DateTime due, bool catchUp) =>
        $"This is the scheduled routine \"{routine.Name}\" ({Schedule(routine).ToLowerInvariant()}), " +
        (catchUp ? $"catching up the run of {due:ddd d MMM HH:mm} that was missed while Revit was closed or busy" : $"the run of {due:ddd d MMM HH:mm}") +
        ". The user may be away, so don't ask questions: do the work and report what you found.\n\n" + routine.Task.Trim();

    /// <summary>A run starts: it goes first in the history (the oldest go past <see cref="MaxRuns"/>) and the routine is up to date.</summary>
    public static RoutineRun Started(Routine routine, DateTime due, DateTime nowUtc, DateTime nowLocal, string chatId, string chatTitle, int job, string model)
    {
        var run = new RoutineRun
        {
            Started = nowUtc, Due = due, CatchUp = nowLocal - due > Late, ChatId = chatId, ChatTitle = chatTitle, Job = job, Model = model,
        };
        routine.LastDue = due;
        routine.Runs.Insert(0, run);
        if (routine.Runs.Count > MaxRuns) routine.Runs.RemoveRange(MaxRuns, routine.Runs.Count - MaxRuns);
        return run;
    }

    /// <summary>The run that job <paramref name="job"/> of chat <paramref name="chatId"/> is, ended: its state and report. False when none.</summary>
    public static bool Ended(List<Routine> routines, string routineId, string chatId, int job, string state, string summary, DateTime nowUtc) =>
        Ended(routines, routineId, chatId, job, state, summary, nowUtc, out _);

    /// <summary>
    /// As above; <paramref name="turnedOff"/> is the routine when this run was its <see cref="FailLimit"/>th failure in a
    /// row of its own, so it turned itself off (On false, <see cref="Routine.TurnedOff"/> says why), else null. Done
    /// starts the count again; stopped (by the user, Pause all, an update, its budget) and a problem that isn't its own
    /// (<see cref="NotItsFault"/>) leave it as it is. A run that ends twice (a check after it) is counted once.
    /// </summary>
    public static bool Ended(List<Routine> routines, string routineId, string chatId, int job, string state, string summary, DateTime nowUtc, out Routine? turnedOff)
    {
        turnedOff = null;
        var routine = routines.FirstOrDefault(r => r.Id == routineId);
        var run = routine?.Runs.FirstOrDefault(r => r.ChatId == chatId && r.Job == job);
        if (routine is null || run is null) return false;
        var counted = run.State is JobBoard.Done or JobBoard.Failed;
        run.State = state;
        run.Summary = summary.Trim();
        run.Ended = nowUtc;
        run.NotItsFault = state == JobBoard.Failed && NotItsFault(run.Summary);
        if (state == JobBoard.Done) routine.Failures = 0; // also a failed run that was sent on and then finished
        if (counted) return true;
        else if (state == JobBoard.Failed && !run.NotItsFault && ++routine.Failures >= FailLimit && routine.On)
        {
            routine.On = false;
            routine.TurnedOffAt = nowUtc;
            routine.TurnedOff = $"Its last {routine.Failures} runs ended with a problem (latest: {Short(run.Summary, 200)}).";
            turnedOff = routine;
        }
        return true;
    }

    /// <summary>Switched On by the user: it starts with a clean count.</summary>
    public static void SwitchedOn(Routine routine)
    {
        routine.On = true;
        routine.Failures = 0;
        routine.TurnedOff = "";
    }

    /// <summary>
    /// A problem that isn't the routine's own, so the same task would work another time: the network or office web filter
    /// blocked it, the sign-in expired, the plan's usage limit was reached, Revit or the model was closed, Claude Code
    /// couldn't start, or Sketch ProMax was updating. These never turn a routine off.
    /// </summary>
    public static bool NotItsFault(string summary) =>
        SignInHealth.LooksBlocked(summary) || SignInHealth.IsNetBlocked(summary) || SignInHealth.LooksExpired(summary) ||
        Regex.IsMatch(summary ?? "",
            @"usage limit|rate limit|limit reached|out of (extra )?usage|overloaded|" +
            @"sign-?in expired|sign in again|not (logged|signed) in|" +
            @"revit (was |is )?(closed|not running|isn't running|stopped responding)|revit closed|" +
            @"no (revit )?model (is )?open|(the )?model (was |is )?closed|open a model first|couldn't reach revit|" +
            @"^it couldn't start\b|while sketch promax updates",
            RegexOptions.IgnoreCase);

    /// <summary>What the user is told (chat and phone) when a routine turned itself off.</summary>
    public static string TurnedOffNote(Routine routine) =>
        $"Routine \"{routine.Name}\" turned itself off. {routine.TurnedOff} Runs stopped by the internet, the sign-in, the plan's " +
        "limit or Revit being closed don't count. Fix the cause, then switch it On again in New chat › Routines.";

    private static string Short(string text, int max)
    {
        var line = Regex.Replace((text ?? "").Trim(), @"\s+", " ");
        return line.Length <= max ? line : line.Substring(0, max).TrimEnd() + "…";
    }

    /// <summary>A run's line in the history: "Thu 30 Oct 02:00 · Done · caught up 08:12 · …".</summary>
    public static string Line(RoutineRun run)
    {
        var sb = new StringBuilder(run.Due.ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture));
        sb.Append(" · ").Append(run.State switch
        {
            JobBoard.Done => "Done",
            JobBoard.Failed => run.NotItsFault ? "Ended with a problem (not counted: not the routine's own)" : "Ended with a problem",
            JobBoard.Stopped => "Stopped",
            _ => "Running",
        });
        if (run.CatchUp) sb.Append(" · caught up ").Append(run.Started.ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture));
        if (run.Model.Length > 0) sb.Append(" · ").Append(run.Model);
        return sb.ToString();
    }
}
