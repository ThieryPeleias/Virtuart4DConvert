using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Globalization;
using System.Reflection;
using MPXJ.Net;

var converterVersion = StableVersion(Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
var mpxjAssembly = typeof(UniversalProjectReader).Assembly;
var mpxjVersion = StableVersion(mpxjAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion)
    ?? StableVersion(mpxjAssembly.GetName().Version?.ToString());

if (args.Length == 1 && args[0] == "--version")
{
    Console.WriteLine(converterVersion ?? "unknown");
    return 0;
}

if (args.Length == 1 && args[0] == "--info")
{
    if (converterVersion == null || mpxjVersion == null)
    {
        Console.Error.WriteLine("Error: assembly version metadata is unavailable.");
        return 1;
    }
    Console.WriteLine(JsonSerializer.Serialize(new { converterVersion, mpxjVersion }));
    return 0;
}

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: Virtuart4DConvert <input> <output.v4d.json>");
    Console.Error.WriteLine("       Virtuart4DConvert --version");
    return 1;
}

var inputPath  = args[0];
var outputPath = args[1];

if (!File.Exists(inputPath))
{
    Console.Error.WriteLine($"Error: Input file not found: {inputPath}");
    return 1;
}

try
{
    ProjectFile project;
    try
    {
        project = new UniversalProjectReader().Read(inputPath);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Error reading file: {ex.Message}");
        return 1;
    }

    if (project == null)
    {
        Console.Error.WriteLine("Error: File could not be parsed.");
        return 1;
    }

    var props = project.ProjectProperties;

    // Project day/week/month for duration, lag and work. Only a null or <= 0 field falls back to its MPXJ default.
    var units = new ProjectTime(
        project,
        props?.MinutesPerDay is > 0 ? props.MinutesPerDay.Value : 480,
        props?.MinutesPerWeek is > 0 ? props.MinutesPerWeek.Value : 2400,
        props?.DaysPerMonth is > 0 ? props.DaysPerMonth.Value : 20);
    var unsupportedLags = 0;

    // --- Calendars ---
    var calendars = new List<CalendarDto>();
    foreach (var cal in project.Calendars)
    {
        if (cal == null) continue;
        if (!TryBuildWorkWeek(cal, out var workWeek, out var workWeekError))
            throw new ConversionException(workWeekError);
        if (!TryBuildExceptions(cal, out var exceptions, out var exceptionError))
            throw new ConversionException(exceptionError);
        if (!TryAppendWorkWeekExceptions(cal, exceptions, out var derivedWeekError))
            throw new ConversionException(derivedWeekError);
        var parent = cal.Parent;
        calendars.Add(new CalendarDto
        {
            Uid             = cal.UniqueID ?? 0,
            Name            = cal.Name ?? "",
            IsBase          = parent == null,
            BaseCalendarUid = parent?.UniqueID ?? -1,
            WorkWeek        = workWeek,
            Exceptions      = exceptions,
        });
    }

    // --- Resources ---
    var resources = new List<ResourceDto>();
    foreach (var res in project.Resources)
    {
        if (res == null) continue;
        var uid = res.UniqueID ?? 0;
        if (uid == 0) continue;
        resources.Add(new ResourceDto
        {
            Uid         = uid,
            Name        = res.Name ?? "",
            Type        = res.Type?.ToString() ?? "Work",
            StdRate     = res.StandardRate?.Amount,
            CalendarUid = res.Calendar?.UniqueID ?? -1,
        });
    }

    // --- Tasks ---
    var customFieldDefs = BuildTaskCustomFields(project);
    var activityCodeDefs = BuildActivityCodeDefs(project);
    var tasks = new List<TaskDto>();
    var omittedUids = new List<(int Uid, string Name)>();
    var seenUids = new HashSet<int>();
    var eligibleCount = 0;
    foreach (var task in project.Tasks)
    {
        if (task == null) continue;
        var uid = task.UniqueID;
        var isSyntheticRoot = uid.HasValue && uid.Value == 0;
        if (isSyntheticRoot) continue;
        if (!uid.HasValue || uid.Value < 0)
            throw new ConversionException($"task uid={(uid?.ToString(CultureInfo.InvariantCulture) ?? "missing")} source=mpxj field=uid value={(uid.HasValue ? "negative" : "missing")}");
        if (!seenUids.Add(uid.Value))
            throw new ConversionException($"task uid={uid.Value} source=mpxj field=uid value=duplicate");
        eligibleCount++;

        if (task.ParentTask != null && task.ParentTask.UniqueID == null)
            throw new ConversionException($"task uid={uid.Value} source=mpxj field=parentUid value=unreadable");

        var preds = new List<PredecessorDto>();
        var taskUnsupportedLags = 0;
        if (task.Predecessors != null)
        {
            foreach (var rel in task.Predecessors)
            {
                if (rel == null) continue;
                if (rel.PredecessorTask == null)
                    throw new ConversionException($"task uid={uid.Value} source=mpxj field=predecessorUid value=unreadable");
                preds.Add(new PredecessorDto
                {
                    Uid      = rel.PredecessorTask.UniqueID ?? 0,
                    Type     = rel.Type?.ToString() ?? "FS",
                    LagHours = LagToHours(rel.Lag, units, ref taskUnsupportedLags),
                });
            }
        }

        var start = task.Start;
        var finish = task.Finish;
        if (start == null && finish == null)
        {
            omittedUids.Add((uid.Value, task.Name ?? ""));
            continue;
        }
        unsupportedLags += taskUnsupportedLags;
        if (start == null || finish == null)
            throw new ConversionException($"task uid={uid.Value} source=mpxj field=dates value=partial");
        if (start.Value > finish.Value)
            throw new ConversionException($"task uid={uid.Value} source=mpxj field=dates value=inverted");

        var assignments = new List<AssignmentDto>();
        if (task.ResourceAssignments != null)
        {
            foreach (var ra in task.ResourceAssignments)
            {
                if (ra == null) continue;
                var resUid = ra.ResourceUniqueID ?? 0;
                if (resUid == 0) continue;
                assignments.Add(new AssignmentDto
                {
                    ResourceUid = resUid,
                    Units       = ra.Units ?? 1.0,
                    WorkHours   = DurationToHours(ra.Work, units),
                });
            }
        }

        var customFields = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var def in customFieldDefs)
        {
            var value = CustomFieldValue(task, def);
            if (!string.IsNullOrEmpty(value)) customFields[def.Key] = value;
        }
        AddActivityCodes(task, uid.Value, activityCodeDefs, customFields);

        tasks.Add(new TaskDto
        {
            Uid                 = uid.Value,
            RowId               = task.ID is > 0 ? task.ID : null,
            Guid                = task.GUID?.ToString(),
            Name                = task.Name ?? "",
            CalendarUid         = task.Calendar?.UniqueID ?? -1,
            Start               = FmtDateTime(start),
            Finish              = FmtDateTime(finish),
            DurationHours       = DurationToHours(task.Duration, units),
            IsSummary           = task.Summary,
            IsMilestone         = task.Milestone,
            OutlineLevel        = task.OutlineLevel ?? 0,
            ParentUid           = task.ParentTask?.UniqueID ?? 0,
            Wbs                 = task.WBS,
            PercentComplete     = task.PercentageComplete,
            ActualStart         = FmtDateTime(task.ActualStart),
            ActualFinish        = FmtDateTime(task.ActualFinish),
            Stop                = FmtDateTime(task.Stop),
            CompleteThrough     = FmtDateTime(task.CompleteThrough),
            // Only a P6 source sets PercentCompleteType; its activity % resolves Duration/Physical/Units.
            ActivityPercentComplete = task.PercentCompleteType != null ? task.ActivityPercentComplete : null,
            LateStart           = FmtDateTime(task.LateStart),
            LateFinish          = FmtDateTime(task.LateFinish),
            Baselines           = BuildBaselines(task, units),
            Cost                = task.Cost.HasValue ? (double?)Convert.ToDouble(task.Cost.Value) : null,
            Accrual             = task.FixedCostAccrual?.ToString(),
            Predecessors        = preds.Count > 0 ? preds : null,
            ResourceAssignments = assignments.Count > 0 ? assignments : null,
            CustomFields        = customFields.Count > 0 ? customFields : null,
        });
    }

    if (eligibleCount > 0 && tasks.Count == 0)
        throw new ConversionException("task source=mpxj field=dates value=all-undated");

    var retainedUids = tasks.Select(t => t.Uid).ToHashSet();
    var omittedSet = omittedUids.Select(o => o.Uid).ToHashSet();
    foreach (var retained in tasks)
    {
        if (retained.ParentUid != 0)
        {
            if (omittedSet.Contains(retained.ParentUid))
                throw new ConversionException($"task uid={retained.Uid} source=mpxj field=parentUid value=omitted-{retained.ParentUid}");
            if (!retainedUids.Contains(retained.ParentUid))
                throw new ConversionException($"task uid={retained.Uid} source=mpxj field=parentUid value=missing-{retained.ParentUid}");
        }
        if (retained.Predecessors == null) continue;
        foreach (var pred in retained.Predecessors)
        {
            if (pred.Uid == 0) continue;
            if (omittedSet.Contains(pred.Uid))
                throw new ConversionException($"task uid={retained.Uid} source=mpxj field=predecessorUid value=omitted-{pred.Uid}");
            if (!retainedUids.Contains(pred.Uid))
                throw new ConversionException($"task uid={retained.Uid} source=mpxj field=predecessorUid value=missing-{pred.Uid}");
        }
    }

    var doc = new RootDto
    {
        SchemaVersion = 1,
        Source = new SourceDto
        {
            Tool         = "Virtuart4DConvert",
            Version      = converterVersion ?? "unknown",
            MpxjVersion  = mpxjAssembly.GetName().Version?.ToString() ?? "unknown",
            OriginalFile = Path.GetFileName(inputPath),
        },
        Currency  = new CurrencyDto { Symbol = props?.CurrencySymbol ?? "", Code = props?.CurrencyCode ?? "" },
        HoursPerDay = (props?.MinutesPerDay is int m && m > 0) ? m / 60.0 : 8.0,
        DefaultCalendarUid = project.ProjectProperties.DefaultCalendarUniqueID ?? -1,
        StatusDate = FmtDateTime(props?.StatusDate),
        Calendars = calendars,
        Tasks     = tasks,
        Resources = resources,
    };

    var json = JsonSerializer.Serialize(doc, new JsonSerializerOptions
    {
        WriteIndented  = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    });
    File.WriteAllText(outputPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    if (omittedUids.Count > 0)
    {
        var sorted = omittedUids.OrderBy(u => u.Uid).ToList();
        var sample = sorted.Take(10)
            .Select(u => $"{u.Uid}:{u.Name.Replace('\n', ' ').Replace('\r', ' ')}");
        var more = sorted.Count > 10 ? $", and {sorted.Count - 10} more" : "";
        Console.Error.WriteLine($"Warning: omitted {sorted.Count} task(s) without start and finish: {string.Join(", ", sample)}{more}");
    }
    if (unsupportedLags > 0)
        Console.Error.WriteLine($"Warning: lag reason=unsupported-or-invalid-lag count={unsupportedLags}");
    return 0;
}
catch (ConversionException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Unexpected error: {ex}");
    return 1;
}

// ── helpers ──────────────────────────────────────────────────────────────────

static string? StableVersion(string? value)
{
    if (string.IsNullOrWhiteSpace(value)) return null;
    var stable = value.Split('+', 2)[0];
    var parts = stable.Split('.');
    return parts.Length == 3 && parts.All(part => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _))
        ? stable
        : null;
}

static string? FmtDateTime(DateTime? dt) =>
    dt.HasValue ? dt.Value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture) : null;

// Baselines 0..10 (0 = MS Project "Baseline"); an entry exists only when start, finish or duration is present. Work, cost and
// fixed cost ride on the entry.
static List<BaselineDto>? BuildBaselines(MPXJ.Net.Task task, ProjectTime units)
{
    List<BaselineDto>? result = null;
    for (var n = 0; n <= 10; n++)
    {
        // GetBaseline*(n) accepts 1..10 only; baseline 0 is the no-index property.
        var start = n == 0 ? task.BaselineStart : task.GetBaselineStart(n);
        var finish = n == 0 ? task.BaselineFinish : task.GetBaselineFinish(n);
        var duration = n == 0 ? task.BaselineDuration : task.GetBaselineDuration(n);
        if (start == null && finish == null && duration == null) continue;
        // Work (hours), cost and fixed cost of the same baseline; null when MPXJ has none for it.
        var work = n == 0 ? task.BaselineWork : task.GetBaselineWork(n);
        var cost = n == 0 ? task.BaselineCost : task.GetBaselineCost(n);
        var fixedCost = n == 0 ? task.BaselineFixedCost : task.GetBaselineFixedCost(n);
        (result ??= []).Add(new BaselineDto
        {
            Number        = n,
            Start         = FmtDateTime(start),
            Finish        = FmtDateTime(finish),
            DurationHours = duration == null ? null : DurationToHours(duration, units),
            WorkHours     = work == null ? null : DurationToHours(work, units),
            Cost          = BaselineMoney(cost),
            FixedCost     = BaselineMoney(fixedCost),
        });
    }
    return result;
}

static double? BaselineMoney(object? value)
{
    if (value == null) return null;
    var amount = Convert.ToDouble(value, CultureInfo.InvariantCulture);
    if (!double.IsFinite(amount))
        throw new ConversionException("source=mpxj field=baseline-cost value=non-finite");
    return amount;
}

static List<CustomFieldDef> BuildTaskCustomFields(ProjectFile project)
{
    // Allowlist of custom field families exposed as Task columns: family token -> max index.
    (string Family, int Max)[] CustomFamilies =
    [
        ("Text", 30), ("Number", 20), ("Flag", 20), ("Date", 10), ("Cost", 10),
        ("Duration", 10), ("Start", 10), ("Finish", 10), ("OutlineCode", 10),
    ];

    // Alias per canonical name, Task class only (Resource/Assignment share the same names).
    var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var cf in project.CustomFields)
    {
        var ft = cf?.FieldType;
        if (ft == null || ft.FieldTypeClass != FieldTypeClass.Task) continue;
        var alias = cf!.Alias?.Trim();
        if (string.IsNullOrEmpty(alias)) continue;
        var canonical = ft.FieldName.Replace(" ", "");
        // An alias that is only the field's own "(Text1)" label means no alias.
        if (alias.Equals($"({canonical})", StringComparison.OrdinalIgnoreCase)
            || alias.Equals($"({ft.FieldName})", StringComparison.OrdinalIgnoreCase)) continue;
        foreach (var suffix in new[] { $" ({canonical})", $" ({ft.FieldName})" })
            if (alias.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                alias = alias[..^suffix.Length].Trim();
                break;
            }
        if (alias.Length > 0) aliases.TryAdd(canonical, alias);
    }

    var defs = new Dictionary<string, CustomFieldDef>(StringComparer.Ordinal);
    // MPXJ.Net's PopulatedFields proxy throws on a FieldType it does not map (16.8+: "Last Scheduled Date"); read the Java set.
    for (var it = project.JavaObject.getPopulatedFields().iterator(); it.hasNext();)
    {
        if (it.next() is not org.mpxj.FieldType ft || ft.getFieldTypeClass() != org.mpxj.FieldTypeClass.TASK) continue;
        var canonical = ft.getName().Replace(" ", "");
        foreach (var (family, max) in CustomFamilies)
        {
            if (!canonical.StartsWith(family, StringComparison.Ordinal)) continue;
            var digits = canonical[family.Length..];
            if (digits.Length == 0 || digits[0] == '0' || !digits.All(char.IsAsciiDigit)
                || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                || index < 1 || index > max) continue;
            var key = aliases.TryGetValue(canonical, out var a) ? $"{a} ({canonical})" : canonical;
            defs[canonical] = new CustomFieldDef(family, index, key);
            break;
        }
    }
    return defs.Values.ToList();
}

static string? CustomFieldValue(MPXJ.Net.Task task, CustomFieldDef def)
{
    var n = def.Index;
    switch (def.Family)
    {
        case "Text":        return task.GetText(n);
        case "OutlineCode": return task.GetOutlineCode(n);
        case "Number":      return FmtNumber(task.GetNumber(n));
        case "Cost":        return FmtNumber(task.GetCost(n));
        case "Flag":        return task.GetFlag(n) ? "Yes" : null;
        case "Date":        return FmtDateTime(task.GetDate(n));
        case "Start":       return FmtDateTime(task.GetStart(n));
        case "Finish":      return FmtDateTime(task.GetFinish(n));
        case "Duration":
        {
            var d = task.GetDuration(n);
            if (d == null || d.DurationValue == 0) return null;
            var token = d.Units switch
            {
                TimeUnit.Minutes => "m", TimeUnit.Hours => "h", TimeUnit.Days => "d", TimeUnit.Weeks => "w",
                TimeUnit.Months => "mo", TimeUnit.Years => "y", TimeUnit.Percent => "%",
                TimeUnit.ElapsedMinutes => "em", TimeUnit.ElapsedHours => "eh", TimeUnit.ElapsedDays => "ed",
                TimeUnit.ElapsedWeeks => "ew", TimeUnit.ElapsedMonths => "emo", TimeUnit.ElapsedYears => "ey",
                TimeUnit.ElapsedPercent => "e%",
                _ => null,
            };
            return token == null ? null : d.DurationValue.ToString("R", CultureInfo.InvariantCulture) + " " + token;
        }
        default: return null;
    }
}

// P6 Activity Codes: one key stem per code type, unique without regard to case (ExtraFields ignores case).
static List<ActivityCodeDef> BuildActivityCodeDefs(ProjectFile project)
{
    var types = new List<(ActivityCode Code, int Id, string Name)>();
    foreach (var code in project.ActivityCodes)
    {
        var name = code?.Name?.Trim();
        if (code?.UniqueID is not int id || string.IsNullOrEmpty(name)) continue;
        types.Add((code, id, name));
    }
    types.Sort((a, b) => a.Id.CompareTo(b.Id));

    // Repeated names (any case) get the scope label.
    var nameCounts = types.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
    var stems = types.Select(t =>
    {
        if (nameCounts[t.Name] < 2) return t.Name;
        var label = t.Code.Scope switch
        {
            ActivityCodeScope.Global => "Global",
            ActivityCodeScope.Eps => "EPS",
            ActivityCodeScope.Project => "Project",
            _ => null,
        };
        return label == null ? t.Name : $"{t.Name} [{label}]";
    }).ToList();

    // A stem still shared by several types (same scope, or a literal "Name [Scope]") gets the type's unique id.
    var stemCounts = stems.GroupBy(s => s, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
    var defs = new List<ActivityCodeDef>();
    var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < types.Count; i++)
    {
        var stem = stemCounts[stems[i]] > 1 ? $"{stems[i]} #{types[i].Id}" : stems[i];
        var valueKey = $"{stem} (ActivityCode)";
        var descriptionKey = $"{stem} (ActivityCode Description)";
        if (!used.Add(valueKey) || !used.Add(descriptionKey))
        {
            Console.Error.WriteLine($"Warning: activity code key collision type={types[i].Id}");
            continue;
        }
        defs.Add(new ActivityCodeDef(types[i].Id, valueKey, descriptionKey, types[i].Code.Values.Count));
    }
    return defs;
}

static void AddActivityCodes(MPXJ.Net.Task task, int uid, List<ActivityCodeDef> defs, SortedDictionary<string, string> target)
{
    var assigned = task.ActivityCodeValues;
    if (defs.Count == 0 || assigned == null || assigned.Count == 0) return;
    var byId = defs.ToDictionary(d => d.TypeId);
    foreach (var (code, leaf) in assigned)
    {
        if (leaf == null || code?.UniqueID is not int typeId || !byId.TryGetValue(typeId, out var def)) continue;
        // Root-to-leaf short codes joined by "."; the walk stops at a repeated value or after more levels than the type has values.
        var segments = new List<string>();
        var seen = new HashSet<int>();
        var cycle = false;
        for (var value = leaf; value != null; value = value.ParentValue)
        {
            if (segments.Count >= def.ValueCount || (value.UniqueID is int valueId && !seen.Add(valueId))) { cycle = true; break; }
            segments.Add(value.Name?.Trim() ?? "");
        }
        if (cycle)
        {
            Console.Error.WriteLine($"Warning: activity code cycle type={typeId} task={uid}");
            continue;
        }
        segments.Reverse();
        if (segments.Any(s => s.Length == 0)) continue;
        target[def.ValueKey] = string.Join(".", segments);
        var description = leaf.Description?.Trim();
        if (!string.IsNullOrEmpty(description)) target[def.DescriptionKey] = description;
    }
}

static string? FmtNumber(double? v) =>
    v.HasValue && v.Value != 0 && double.IsFinite(v.Value) ? Convert.ToDouble(v.Value).ToString("R", CultureInfo.InvariantCulture) : null;

static string[] FmtRange(TimeOnly start, TimeOnly end)
{
    var endText = start == TimeOnly.MinValue && end == TimeOnly.MinValue
        ? "24:00:00"
        : end.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    return [start.ToString("HH:mm:ss", CultureInfo.InvariantCulture), endText];
}

static bool IsPercent(Duration d) => d.Units is TimeUnit.Percent or TimeUnit.ElapsedPercent;

// Hours of a Duration by the project's own day, week and month. Percent is not time: 0.
static double DurationToHours(Duration? d, ProjectTime t)
{
    if (d == null || IsPercent(d)) return 0;
    var hours = d.Units is TimeUnit unit
        ? Duration.ConvertUnits(t.Project, d.DurationValue, unit, TimeUnit.Hours, t.MinutesPerDay, t.MinutesPerWeek, t.DaysPerMonth).DurationValue
        : d.DurationValue;
    if (!double.IsFinite(hours))
        throw new ConversionException("source=mpxj field=duration value=non-finite");
    return hours;
}

// A non-zero percent lag has no hours: 0, counted once per lag. Zero is zero in any unit.
static double LagToHours(Duration? lag, ProjectTime t, ref int unsupported)
{
    if (lag != null && IsPercent(lag))
    {
        if (lag.DurationValue != 0) unsupported++;
        return 0;
    }
    return DurationToHours(lag, t);
}

static string CalendarError(ProjectCalendar cal, string field, string value) =>
    $"calendar uid={cal.UniqueID?.ToString(CultureInfo.InvariantCulture) ?? "missing"} source=mpxj field={field} value={value} (name={cal.Name ?? ""})";

static bool TryBuildWorkWeek(ProjectCalendar cal, out List<WorkDayDto> result, out string error)
{
    // MPXJ.Net CalendarDayTypes/CalendarHours are Sunday-first: 0=Sun..6=Sat.
    string[] dayNames = ["MON", "TUE", "WED", "THU", "FRI", "SAT", "SUN"];
    int[] sourceIndexes = [1, 2, 3, 4, 5, 6, 0];
    result = [];
    error = string.Empty;

    var types = cal.CalendarDayTypes;
    var hours = cal.CalendarHours;
    if (types == null || hours == null || types.Length != 7 || hours.Length != 7)
    {
        error = CalendarError(cal, "CalendarDayTypes", "missing");
        return false;
    }

    for (int modelDay = 0; modelDay < 7; ++modelDay)
    {
        var sourceDay = sourceIndexes[modelDay];
        var dayType = types[sourceDay];
        var ranges = new List<string[]>();
        bool defined;

        if (dayType == null || dayType == DayType.Default)
        {
            defined = false;
        }
        else if (dayType == DayType.NonWorking)
        {
            defined = true;
        }
        else if (dayType == DayType.Working)
        {
            defined = true;
            var dayHours = hours[sourceDay];
            if (dayHours == null)
            {
                error = CalendarError(cal, "CalendarHours", $"missing day={dayNames[modelDay]}");
                return false;
            }
            foreach (var range in dayHours)
            {
                if (range == null || range.Start == null || range.End == null)
                {
                    error = CalendarError(cal, "TimeOnlyRange", $"unreadable day={dayNames[modelDay]}");
                    return false;
                }
                if (range.End.Value <= range.Start.Value && range.End.Value != TimeOnly.MinValue)
                {
                    error = CalendarError(cal, "TimeOnlyRange", $"invalid day={dayNames[modelDay]}");
                    return false;
                }
                ranges.Add(FmtRange(range.Start.Value, range.End.Value));
            }
            if (ranges.Count == 0)
            {
                error = CalendarError(cal, "CalendarHours", $"empty day={dayNames[modelDay]}");
                return false;
            }
        }
        else
        {
            error = CalendarError(cal, "CalendarDayTypes", $"unreadable day={dayNames[modelDay]}");
            return false;
        }

        result.Add(new WorkDayDto { Day = dayNames[modelDay], Defined = defined, Ranges = ranges });
    }
    return true;
}

static bool TryBuildExceptions(ProjectCalendar cal, out List<CalendarExceptionDto> result, out string error)
{
    result = [];
    error = string.Empty;
    if (cal.CalendarExceptions == null)
    {
        return true;
    }

    foreach (var exception in cal.CalendarExceptions)
    {
        if (exception == null)
        {
            error = CalendarError(cal, "CalendarException", "unreadable");
            return false;
        }
        if (exception.FromDate == null || exception.ToDate == null)
        {
            error = CalendarError(cal, "CalendarException", "missing-date");
            return false;
        }
        var recurring = exception.Recurring;
        if (recurring != null)
        {
            bool bRecurringValid;
            try
            {
                bRecurringValid = recurring.Valid;
            }
            catch
            {
                error = CalendarError(cal, "Exception.Type", $"invalid exception={exception.Name ?? ""}");
                return false;
            }
            if (!bRecurringValid)
            {
                error = CalendarError(cal, "Exception.Type", $"invalid exception={exception.Name ?? ""}");
                return false;
            }
            if (recurring.RecurrenceType == null
                || (recurring.RecurrenceType != MPXJ.Net.RecurrenceType.Yearly
                    && recurring.RecurrenceType != MPXJ.Net.RecurrenceType.Weekly))
            {
                error = CalendarError(cal, "Exception.Type", recurring.RecurrenceType?.ToString() ?? "missing");
                return false;
            }
            if (exception.ExpandedExceptions == null || exception.ExpandedExceptions.Count == 0)
            {
                error = CalendarError(cal, "CalendarException", $"unexpanded exception={exception.Name ?? ""}");
                return false;
            }
            var recurrenceType = recurring.RecurrenceType == MPXJ.Net.RecurrenceType.Weekly
                ? 9
                : recurring.Relative ? 3 : 2;
            foreach (var expanded in exception.ExpandedExceptions)
            {
                if (!TryAddException(cal, exception.Name ?? "", expanded, recurrenceType, result, out error))
                    return false;
            }
        }
        else if (!TryAddException(cal, exception.Name ?? "", exception, 9, result, out error))
        {
            return false;
        }
    }
    return true;
}

static bool TryAppendWorkWeekExceptions(ProjectCalendar cal, List<CalendarExceptionDto> emitted, out string error)
{
    const long MaxWorkWeekExpansionDays = 100000;
    error = string.Empty;
    var weeks = cal.WorkWeeks;
    if (weeks == null || weeks.Count == 0) return true;

    long totalDays = 0;
    bool allDefault = true;
    foreach (var week in weeks)
    {
        if (week == null) { error = CalendarError(cal, "WorkWeeks", "unreadable"); return false; }
        var range = week.DateRange;
        if (range == null || range.Start == null || range.End == null || range.Start.Value > range.End.Value)
        {
            error = CalendarError(cal, "WorkWeeks", "invalid-range");
            return false;
        }
        totalDays += (range.End.Value.DayNumber - range.Start.Value.DayNumber) + 1;
        foreach (var dow in Enum.GetValues<DayOfWeek>())
        {
            var dayType = week.GetCalendarDayType(dow);
            if (dayType == null || dayType == DayType.Default) continue;
            allDefault = false;
            var hours = week.GetCalendarHours(dow);
            if (dayType == DayType.Working && (hours == null || hours.Count == 0))
            { error = CalendarError(cal, "WorkWeeks", $"working-without-hours day={dow}"); return false; }
        }
    }
    if (totalDays > MaxWorkWeekExpansionDays)
    {
        error = CalendarError(cal, "WorkWeeks", $"expansion-limit days={totalDays} max={MaxWorkWeekExpansionDays}");
        return false;
    }
    if (allDefault) return true;

    var covered = emitted
        .Select(e => (From: DateOnly.ParseExact(e.From, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                      To:   DateOnly.ParseExact(e.To,   "yyyy-MM-dd", CultureInfo.InvariantCulture)))
        .ToList();
    var seen = new HashSet<DateOnly>();
    long emittedDays = 0;
    foreach (var derived in cal.ExpandedCalendarExceptionsWithWorkWeeks)
    {
        if (derived == null || derived.FromDate == null || derived.ToDate == null)
        { error = CalendarError(cal, "WorkWeeks", "derived-unreadable-date"); return false; }
        var ranges = new List<string[]>();
        foreach (var r in derived)
        {
            if (r == null || r.Start == null || r.End == null)
            { error = CalendarError(cal, "WorkWeeks", $"derived-unreadable-range name={derived.Name ?? ""}"); return false; }
            ranges.Add(FmtRange(r.Start.Value, r.End.Value));
        }
        var from = derived.FromDate.Value;
        var to   = derived.ToDate.Value;
        for (var date = from; date <= to; date = date.AddDays(1))
        {
            if (++emittedDays > MaxWorkWeekExpansionDays)
            { error = CalendarError(cal, "WorkWeeks", $"expansion-limit days={emittedDays} max={MaxWorkWeekExpansionDays}"); return false; }
            if (!seen.Add(date)) continue;
            if (covered.Any(c => date >= c.From && date <= c.To)) continue;
            emitted.Add(new CalendarExceptionDto
            {
                Name = derived.Name ?? "",
                From = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                To   = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Working = ranges.Count > 0,
                Ranges = ranges,
                RecurrenceType = 9,
            });
            if (date == DateOnly.MaxValue) break;
        }
    }
    return true;
}

static bool TryAddException(ProjectCalendar cal, string name, ProjectCalendarException exception,
    int recurrenceType, List<CalendarExceptionDto> result, out string error)
{
    error = string.Empty;
    if (exception == null || exception.FromDate == null || exception.ToDate == null)
    {
        error = CalendarError(cal, "CalendarException", "unreadable-date");
        return false;
    }
    if (exception.FromDate.Value > exception.ToDate.Value)
    {
        error = CalendarError(cal, "CalendarException", $"inverted exception={name}");
        return false;
    }
    var ranges = new List<string[]>();
    foreach (var range in exception)
    {
        if (range == null || range.Start == null || range.End == null)
        {
            error = CalendarError(cal, "TimeOnlyRange", $"unreadable exception={name}");
            return false;
        }
        ranges.Add([
            range.Start.Value.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            range.End.Value.ToString("HH:mm:ss", CultureInfo.InvariantCulture)]);
    }
    result.Add(new CalendarExceptionDto
    {
        Name = name,
        From = exception.FromDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        To = exception.ToDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        Working = ranges.Count > 0,
        Ranges = ranges,
        RecurrenceType = recurrenceType,
    });
    return true;
}

// ── DTOs ─────────────────────────────────────────────────────────────────────

record RootDto
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; }
    [JsonPropertyName("source")]        public SourceDto Source { get; init; } = null!;
    [JsonPropertyName("currency")]      public CurrencyDto Currency { get; init; } = null!;
    [JsonPropertyName("hoursPerDay")]   public double HoursPerDay { get; init; }
    [JsonPropertyName("defaultCalendarUid")] public int DefaultCalendarUid { get; init; }
    [JsonPropertyName("statusDate")]    public string? StatusDate { get; init; }
    [JsonPropertyName("calendars")]     public List<CalendarDto> Calendars { get; init; } = [];
    [JsonPropertyName("tasks")]         public List<TaskDto> Tasks { get; init; } = [];
    [JsonPropertyName("resources")]     public List<ResourceDto> Resources { get; init; } = [];
}

record SourceDto
{
    [JsonPropertyName("tool")]         public string Tool { get; init; } = "";
    [JsonPropertyName("version")]      public string Version { get; init; } = "";
    [JsonPropertyName("mpxjVersion")]  public string MpxjVersion { get; init; } = "";
    [JsonPropertyName("originalFile")] public string OriginalFile { get; init; } = "";
}

record CurrencyDto
{
    [JsonPropertyName("symbol")] public string Symbol { get; init; } = "";
    [JsonPropertyName("code")]   public string Code { get; init; } = "";
}

record CalendarDto
{
    [JsonPropertyName("uid")]             public int Uid { get; init; }
    [JsonPropertyName("name")]            public string Name { get; init; } = "";
    [JsonPropertyName("isBase")]          public bool IsBase { get; init; }
    [JsonPropertyName("baseCalendarUid")] public int BaseCalendarUid { get; init; }
    [JsonPropertyName("workWeek")]        public List<WorkDayDto> WorkWeek { get; init; } = [];
    [JsonPropertyName("exceptions")]      public List<CalendarExceptionDto> Exceptions { get; init; } = [];
}

record WorkDayDto
{
    [JsonPropertyName("day")]     public string Day { get; init; } = "";
    [JsonPropertyName("defined")] public bool Defined { get; init; }
    [JsonPropertyName("ranges")]  public List<string[]> Ranges { get; init; } = [];
}

record CalendarExceptionDto
{
    [JsonPropertyName("name")]           public string Name { get; init; } = "";
    [JsonPropertyName("from")]           public string From { get; init; } = "";
    [JsonPropertyName("to")]             public string To { get; init; } = "";
    [JsonPropertyName("working")]        public bool Working { get; init; }
    [JsonPropertyName("ranges")]         public List<string[]>? Ranges { get; init; }
    [JsonPropertyName("recurrenceType")] public int? RecurrenceType { get; init; }
}

record TaskDto
{
    [JsonPropertyName("uid")]                 public int Uid { get; init; }
    [JsonPropertyName("rowId")]               public int? RowId { get; init; }
    [JsonPropertyName("guid")]                public string? Guid { get; init; }
    [JsonPropertyName("name")]                public string Name { get; init; } = "";
    [JsonPropertyName("calendarUid")]         public int CalendarUid { get; init; }
    [JsonPropertyName("start")]               public string? Start { get; init; }
    [JsonPropertyName("finish")]              public string? Finish { get; init; }
    [JsonPropertyName("durationHours")]       public double DurationHours { get; init; }
    [JsonPropertyName("isSummary")]           public bool IsSummary { get; init; }
    [JsonPropertyName("isMilestone")]         public bool IsMilestone { get; init; }
    [JsonPropertyName("outlineLevel")]        public int OutlineLevel { get; init; }
    [JsonPropertyName("parentUid")]           public int ParentUid { get; init; }
    [JsonPropertyName("wbs")]                 public string? Wbs { get; init; }
    [JsonPropertyName("percentComplete")]     public double? PercentComplete { get; init; }
    [JsonPropertyName("actualStart")]         public string? ActualStart { get; init; }
    [JsonPropertyName("actualFinish")]        public string? ActualFinish { get; init; }
    [JsonPropertyName("stop")]                public string? Stop { get; init; }
    [JsonPropertyName("completeThrough")]     public string? CompleteThrough { get; init; }
    [JsonPropertyName("activityPercentComplete")] public double? ActivityPercentComplete { get; init; }
    [JsonPropertyName("lateStart")]           public string? LateStart { get; init; }
    [JsonPropertyName("lateFinish")]          public string? LateFinish { get; init; }
    [JsonPropertyName("baselines")]           public List<BaselineDto>? Baselines { get; init; }
    [JsonPropertyName("cost")]                public double? Cost { get; init; }
    [JsonPropertyName("accrual")]             public string? Accrual { get; init; }
    [JsonPropertyName("predecessors")]        public List<PredecessorDto>? Predecessors { get; init; }
    [JsonPropertyName("resourceAssignments")] public List<AssignmentDto>? ResourceAssignments { get; init; }
    [JsonPropertyName("customFields")]        public SortedDictionary<string, string>? CustomFields { get; init; }
}

record BaselineDto
{
    [JsonPropertyName("number")]        public int Number { get; init; }
    [JsonPropertyName("start")]         public string? Start { get; init; }
    [JsonPropertyName("finish")]        public string? Finish { get; init; }
    [JsonPropertyName("durationHours")] public double? DurationHours { get; init; }
    [JsonPropertyName("workHours")]     public double? WorkHours { get; init; }
    [JsonPropertyName("cost")]          public double? Cost { get; init; }
    [JsonPropertyName("fixedCost")]     public double? FixedCost { get; init; }
}

record CustomFieldDef(string Family, int Index, string Key);

record ActivityCodeDef(int TypeId, string ValueKey, string DescriptionKey, int ValueCount);

record ProjectTime(ProjectFile Project, double MinutesPerDay, double MinutesPerWeek, double DaysPerMonth);

record PredecessorDto
{
    [JsonPropertyName("uid")]      public int Uid { get; init; }
    [JsonPropertyName("type")]     public string Type { get; init; } = "FS";
    [JsonPropertyName("lagHours")] public double LagHours { get; init; }
}

record AssignmentDto
{
    [JsonPropertyName("resourceUid")] public int ResourceUid { get; init; }
    [JsonPropertyName("units")]       public double Units { get; init; }
    [JsonPropertyName("workHours")]   public double WorkHours { get; init; }
}

record ResourceDto
{
    [JsonPropertyName("uid")]         public int Uid { get; init; }
    [JsonPropertyName("name")]        public string Name { get; init; } = "";
    [JsonPropertyName("type")]        public string Type { get; init; } = "Work";
    [JsonPropertyName("stdRate")]     public double? StdRate { get; init; }
    [JsonPropertyName("calendarUid")] public int CalendarUid { get; init; }
}

sealed class ConversionException : Exception
{
    public ConversionException(string message) : base(message) { }
}
