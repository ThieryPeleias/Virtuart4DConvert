<div align="center">

# 🏗️ Virtuart4DConvert

**CLI tool that converts MPP / XER / P6 / XPP construction schedules to the `v4d.json` format.**

[![Website](https://img.shields.io/badge/🌐_Website-virtuart4d.com-007586?style=for-the-badge)](https://virtuart4d.com/)
[![Unreal Engine](https://img.shields.io/badge/Unreal_Engine-5.7-0E1128?style=for-the-badge&logo=unrealengine&logoColor=white)](https://www.unrealengine.com/)
[![.NET](https://img.shields.io/badge/.NET_8.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/License-Proprietary-red?style=for-the-badge)](https://virtuart4d.com/)

![platform](https://img.shields.io/badge/platform-Windows-blue?style=flat-square)
![build](https://img.shields.io/badge/build-self--contained-brightgreen?style=flat-square)
![status](https://img.shields.io/badge/status-production-success?style=flat-square)

*Consumed by the [Virtuart4D](https://virtuart4d.com/) Unreal Engine plugin for **BIM 4D planning & immersive visualization**. Uses [MPXJ.Net](https://mpxj.org) internally.*

</div>

---

> [!NOTE]
> **Virtuart** offers BIM 4D planning and immersive Unreal Engine visualization solutions to transform how you plan and showcase your projects. Learn more at [virtuart4d.com](https://virtuart4d.com/).

> [!IMPORTANT]
> This tool produces a **self-contained Windows executable** — no .NET runtime installation is required on the target machine.

## 📖 Table of Contents

<table><tr><td>

- [🔧 Build from Source](#-build-from-source)
  - [1. Install .NET SDK](#1-install-net-sdk)
  - [2. Clone the Repo](#2-clone-the-repo)
  - [3. Run the Build Script](#3-run-the-build-script)
- [📦 Install into the Plugin](#-install-into-the-plugin)
  - [Option A — Via the Plugin Dialog (Recommended)](#option-a--via-the-plugin-dialog-recommended)
  - [Option B — Manual Extraction](#option-b--manual-extraction)
- [📜 Licenses](#-licenses)

</td></tr></table>

## 🔧 Build from Source

### 1. Install .NET SDK

Check if already installed:

```bash
dotnet --version
```

> [!TIP]
> If missing or below **8.x**, download from: [dotnet.microsoft.com/download/dotnet/8.0](https://dotnet.microsoft.com/download/dotnet/8.0)

### 2. Clone the Repo

```bash
git clone https://github.com/ThieryPeleias/Virtuart4DConvert.git
cd Virtuart4DConvert
```

### 3. Run the Build Script

```bash
build.bat              # developer mode
build.bat 16.11.0     # exact expected MPXJ pin
```

Neither mode mutates the project or upgrades packages. Both require NuGet access when uncached,
publish a self-contained win-x64 executable, and verify dependencies, licenses, PDB absence, and
the executable-owned `--version`/`--info` identity before replacing the ZIP. Offline operation is
not guaranteed. Release builds use a committed source tree.

<details open>
<summary><b>What the script does</b></summary>

| Step | Description |
|------|-------------|
| 🔎 | Developer mode reports available MPXJ.Net updates without changing the pin |
| 📥 | Downloads all dependencies from NuGet (first run takes a few minutes) |
| ⚙️ | Compiles and publishes a self-contained Windows exe |
| 🧹 | Suppresses `.pdb` debug symbols at publish |
| 📄 | Bundles the `licenses/` folder |
| 📦 | Produces `zip\Virtuart4DConvert.zip` and `zip\Virtuart4DConvert.zip.sha256` |
| 🗑️ | Deletes staging files — only the ZIP and its `.sha256` remain |

</details>

**Output:** `zip\Virtuart4DConvert.zip` and `zip\Virtuart4DConvert.zip.sha256`

### Publishing a release

Upload both files, so users can check the download:

```bash
gh release create <tag> zip\Virtuart4DConvert.zip zip\Virtuart4DConvert.zip.sha256
```

To check a download, compare the hash with the first token of the `.sha256` file (case-insensitive):

```powershell
(Get-FileHash Virtuart4DConvert.zip -Algorithm SHA256).Hash
Get-Content Virtuart4DConvert.zip.sha256
```

---

## 📅 Calendar recurrences (`since 0.1.5`)

Yearly MPXJ exceptions keep their existing recurrence types. Weekly exceptions expand into one dated type-9 exception per MPXJ-provided occurrence, preserving its name, working state, and ranges. Other exposed recurrence types remain unsupported and fail conversion.

## ⏱️ Durations, lags and work (since 0.1.8)

`durationHours`, `lagHours` and `workHours` use the project's own day, week and month (MPXJ
`MinutesPerDay`, `MinutesPerWeek`, `DaysPerMonth`; a missing or zero field uses 480 / 2400 / 20), the same
day that `hoursPerDay` reports. Before 0.1.8 a day was always 8 h, a week 40 h and a month 160 h. Projects with
the default 8 h day produce the same numbers as before.

A relation lag in percent has no hours: it is written as `0`, and the converter prints once to stderr
`Warning: lag reason=unsupported-or-invalid-lag count=<n>`. A percent duration is also written as `0`. A zero lag is
never counted.

## 🔢 Task row ID (`rowId`, since 0.1.9)

Each task may carry an optional `"rowId": <int>`: the MPXJ `Task.ID`, the row number MS Project shows in its grey
left column (it counts every row, collapsed subtasks included, and MS Project renumbers it when a row is inserted,
removed or moved). Display only: `uid` stays the identity. The addition is backward compatible: `schemaVersion`
stays `1`, the member is omitted when MPXJ gives no `ID` or an `ID` below 1, and consumers that do not know it
ignore it. A task omitted for missing dates does not renumber the others, so the `rowId` values of the kept tasks
keep the gaps of the source. Other formats report whatever number MPXJ assigns; the converter invents none.

## ⬆️ MPXJ 16.11 (since 0.1.10)

MPXJ.Net 16.7.0 could hang while it read some `.mpp` files (one core at 100% and memory growing until the process was
killed). 0.1.10 builds on MPXJ.Net 16.11.0, which reads them. MPXJ.Net 16.8 and later have no proxy for the P6
project field `Last Scheduled Date`, so the task custom fields are read from the Java set of populated fields
(`getPopulatedFields()`, filtered to the Task field class); the output is the same. With duplicate task UIDs, MPXJ
16.11 also renumbers the `rowId` of the duplicate.

## 📊 Baselines, actuals, late dates and Status Date (since 0.1.11)

0.1.11 exports typed schedule-view data. The addition is backward compatible: `schemaVersion` stays `1`, every
member is omitted when MPXJ gives no value (no `null`, no `0` placeholder), no existing member changes, and
consumers that do not know the members ignore them. The task `start`, `finish` and `durationHours` stay MPXJ
`task.Start`, `task.Finish` and `task.Duration` (the forecast schedule: actual dates once a task started).

Optional members of each task, all dates as `yyyy-MM-ddTHH:mm:ss` (the format of `start` and `finish`, no time
zone):

| Member | MPXJ.Net 16.11.0 source |
|---|---|
| `actualStart`, `actualFinish` | `Task.ActualStart`, `Task.ActualFinish` (`DateTime?`) |
| `stop` | `Task.Stop` (`DateTime?`; end of the actual portion of a started task) |
| `lateStart`, `lateFinish` | `Task.LateStart`, `Task.LateFinish` (`DateTime?`) |
| `percentComplete` | `Task.PercentageComplete` (`double?`, as before) |
| `baselines` | array, see below |

`baselines` is an array sorted by `number`, with one entry per baseline `0..10` that has a start, a finish or a
duration. Baseline `0` is the MS Project "Baseline" (`Task.BaselineStart`, `BaselineFinish`, `BaselineDuration`);
`1..10` are "Baseline 1".."Baseline 10" (`Task.GetBaselineStart(n)`, `GetBaselineFinish(n)`,
`GetBaselineDuration(n)`; MPXJ rejects `n = 0` there). Each entry carries `number` and any of `start`, `finish`
(dates as above) and `durationHours` (same unit and conversion as the task `durationHours`: hours by the project's
own day, week and month; a percent duration is `0`). The array is omitted when the task has no baseline.

Since 0.1.12 each entry also carries `workHours`, `cost` and `fixedCost` (`Task.BaselineWork` / `GetBaselineWork(n)`,
`BaselineCost` / `GetBaselineCost(n)`, `BaselineFixedCost` / `GetBaselineFixedCost(n)`). `workHours` uses the same hours
conversion as `durationHours`; `cost` and `fixedCost` are plain numbers in the project currency. Each is omitted when MPXJ
has none for that baseline. The entry condition is unchanged (a start, a finish or a duration). A non-finite work or
cost fails the conversion, as a bad duration does.

Optional member of the root object: `statusDate` (`ProjectProperties.StatusDate`, same date format), omitted when
the project has none.

```json
{
  "statusDate": "2027-01-06T17:00:00",
  "tasks": [
    {
      "uid": 1, "start": "2027-01-04T08:00:00", "finish": "2027-01-06T17:00:00", "durationHours": 24,
      "percentComplete": 40,
      "actualStart": "2027-01-04T08:00:00", "stop": "2027-01-05T17:00:00",
      "lateStart": "2027-01-05T08:00:00", "lateFinish": "2027-01-07T17:00:00",
      "baselines": [
        { "number": 0,  "start": "2027-01-04T08:00:00", "finish": "2027-01-05T17:00:00", "durationHours": 16,
          "workHours": 16, "cost": 1250.5, "fixedCost": 0 },
        { "number": 2,  "start": "2027-01-05T08:00:00", "finish": "2027-01-06T17:00:00", "durationHours": 16 },
        { "number": 10, "start": "2027-01-06T08:00:00", "finish": "2027-01-08T17:00:00", "durationHours": 24 }
      ]
    }
  ]
}
```

Limits: values are whatever MPXJ reads for the format (the P6 `.xer` samples give baseline `0` and late dates;
MSPDI XML fills only the fields the file contains). A value MPXJ cannot read stays absent.

## 🏷️ Task custom fields (`customFields`, since 0.1.4)

Each task may carry an optional `"customFields": {"<key>": "<value>"}` object. The addition is
backward compatible: `schemaVersion` stays `1`, the object is omitted when empty, and consumers
that do not know it ignore it. Keys are sorted (ordinal), so the output is deterministic.

- **Fields:** Task entity only — Text1-30, Number1-20, Flag1-20, Date1-10, Cost1-10, Duration1-10,
  Start1-10, Finish1-10, OutlineCode1-10, and only fields MPXJ reports as populated. Enterprise,
  baseline and Resource/Assignment fields are never emitted.
- **Key:** `"<alias> (<Name>)"` when the project defines an alias, otherwise `"<Name>"`
  (e.g. `AREA_CODE (Text1)`, `Number2`, `OutlineCode3`). A trailing `(<Name>)` already present in the
  alias is stripped first (case-insensitive), so MPP and MSPDI XML give the same key. Since 0.1.6 an
  alias that is only `(<Name>)` (e.g. `(Text1)`) counts as no alias, so the key is `Text1`.
- **Value** (always a string, invariant culture): Text/OutlineCode as-is; Number/Cost as the shortest
  round-trip decimal (`"R"`); Flag only when true (`Yes`); Date/Start/Finish as
  `yyyy-MM-ddTHH:mm:ss`; Duration as `<value> <unit>` with units `m h d w mo y %` and elapsed
  `em eh ed ew emo ey e%`.
- **Limits:** empty values are omitted, and so are `0`, `false` and zero durations (MPP returns those
  defaults for an empty field, so they cannot be told apart). In MSPDI XML an outline code that
  references only a GUID resolves empty and is omitted; Cost/Number values are whatever MPXJ reads
  (it may rescale currency), never the raw XML text. Since 0.1.6 non-finite Number/Cost values
  (`NaN`, `Infinity`) are omitted. Renaming an alias in MS Project changes the key.

## 🧩 Primavera P6 Activity Codes (`since 0.1.7`)

P6 Activity Codes (Area, Discipline, Floor...) are written into the same `customFields` map of each
task. Nothing else in the JSON changes (`schemaVersion` stays `1`).

- **Value key:** `"<type name> (ActivityCode)"`; the value is the short code of the assigned value. A
  hierarchical value joins the short codes from the root to the leaf with `.` (e.g. `BL.A`).
- **Description key:** `"<type name> (ActivityCode Description)"`; the leaf description, only when not empty.
- **Repeated type names** (any case) get the scope label `[Global]`, `[EPS]` or `[Project]`; types that
  still share a name and scope also get `#<type id>` (e.g. `Lote [Project] #105 (ActivityCode)`).
- **Limits:** a type with no value on the task, or an empty short code, emits nothing. A `.` inside a
  short code is ambiguous. P6 UDFs, Resource Codes and Project Codes are not read.
- **Source:** any format in which MPXJ reads Activity Codes (XER, and P6 XML best-effort).

---

## 📦 Install into the Plugin

Two options:

### Option A — Via the Plugin Dialog (Recommended)

In the Unreal Editor, open the Virtuart4D panel and click **New (Pro)**.
When the *Pro Import Mode* dialog appears, click **Install from ZIP**
and select `zip\Virtuart4DConvert.zip`.
The plugin extracts it automatically and enables Pro mode.

### Option B — Manual Extraction

Extract `zip\Virtuart4DConvert.zip` directly into:

```
<UE project>\Plugins\Virtuart4DPlugin\Binaries\ThirdPartyTools\Virtuart4DConvert\
```

> [!WARNING]
> After extraction, that folder **must** contain `Virtuart4DConvert.exe` at its root.

---

## 📜 Licenses

`licenses/` contains license texts for all bundled libraries, required for LGPL and Apache 2.0 compliance:

| Library | License |
|---------|---------|
| [MPXJ](https://mpxj.org) by Jon Iles | GNU LGPL 2.1 or later |
| Apache POI | Apache 2.0 |
| jsoup | MIT |
| SQLite JDBC | Apache 2.0 |
| RTF Parser Kit | Apache 2.0 |

---

<div align="center">

**[🌐 Website](https://virtuart4d.com/)** · **[📦 MPXJ](https://mpxj.org)**

</div>
