---
name: codebase-lessons
description: Curated, reusable lessons about this codebase (build quirks, conventions, gotchas) accumulated across work streams. Preloaded into package agents; read-only for them, curated by the Team Lead.
user-invocable: false
metadata:
  source: codebase-lessons template v5.0
---

## Codebase Lessons
**Rules for agents:**
- Apply these when relevant.
- Never edit this file; report new lessons in your handover's Lessons section.

**Rules for the Team Lead (curator):**
- One line per lesson, tagged with the source work stream.
- Keep only reusable, codebase-level lessons; remove superseded or duplicate lines.
- Keep the file under 80 lines.
- This file merges with `merge=union`, so dedupe at release.

### Build & Tooling
- `dotnet test` with xunit.v3 on the .NET 10 SDK needs root `global.json` `{"test":{"runner":"Microsoft.Testing.Platform"}}`; VSTest mode fails. (WS-1.1)
- A fresh worktree needs `dotnet restore src/SayWhat.sln` before `dotnet test`; without it the test run fails with "using VSTest test runner" despite `global.json`. Restore again after adding a project reference, or a `--no-restore` build reports the new types as missing (CS0234). (WS-1.2, WS-2.7)
- After writing files by hand, run `dotnet format whitespace` (not `--verify-no-changes`) to apply the repo line-ending style. (WS-1.4)
- Opt-in live tests use xunit.v3 `Assert.SkipUnless(condition, reason)` with the git-ignored `src/SayWhat.Tests/.model-cache/` via `ModelTestCache.cs`. `LiveLogIngestTests` is switched on by `SAYWHAT_LIVE=1` (its Developer steps by `SAYWHAT_LIVE_STEP`), not `SAYWHAT_RUN_INTEGRATION`. The full opt-in run (about 11 minutes) also needs `SAYWHAT_RUN_INTEGRATION`, `SAYWHAT_LIVE_DOWNLOADS`, `SAYWHAT_FETCH_TEST_MODELS` and `SAYWHAT_FETCH_TEST_SDE`. (WS-1.4, WS-2.Integration)
- App XAML that uses any type of the app's own assembly (`{x:Static}`, `xmlns` local, `DataType`, a custom element) or the MSBuild-generated `Strings` class fails the build (CS0234 in the `_wpftmp` project); set such values and build such templates in code-behind. (WS-2.1, WS-2.2, WS-2.7)
- `UseWPF` projects get no implicit `System.IO` using; add `using System.IO;`. (WS-2.1)
- A `Dispatcher.UnhandledException` handler that sets `Handled` can swallow a failure inside `Window.Show()`; do not mark exceptions handled while a window is opening. (WS-2.1)
- WPF `ResourceDictionary` files load in tests with no `Application` through `Application.LoadComponent(new Uri("/SayWhat;component/...", UriKind.Relative))`. (WS-2.2)
- WPF windows and views can be tested without showing them, on an STA thread: read controls with `FindName`, click with `RaiseEvent`, raise `LoadedEvent` for work started on `Loaded`, use `Measure`/`Arrange`/`UpdateLayout` for virtualisation and scrolling, and pump the dispatcher; `Close()` still raises `Closed`. For keyboard tests show the window and raise `PreviewKeyDown` then `KeyDown` on `Keyboard.FocusedElement`; skip when it gets no focus. (WS-2.2, WS-2.7)
- `Application.LoadComponent` (run by every `InitializeComponent`) is not thread-safe: a concurrent first load breaks that XAML for the rest of the process. `SayWhat.App.Tests` therefore runs one test at a time through `[assembly: Parallelization(Mode = ParallelMode.None)]` (xunit.v3 4.0.3 rejects `CollectionBehavior(DisableTestParallelization)`); keep it. (WS-2.7)
- A WPF `ListBox` bound to a `ListCollectionView` selects its first item unless `IsSynchronizedWithCurrentItem="False"`; a grouped one needs `ScrollViewer.CanContentScroll="False"` or it scrolls a whole group at a time. (WS-2.7)
- A test STA thread that creates WPF windows must shut down its dispatcher (use `StaThread.cs`), or the run exits 1 with "Foreground threads were left running" while every test passes. (WS-2.2)

### Conventions
- xUnit v3 test projects declare `<Using Include="Xunit" />`; no `xunit3` template is installed, so create test projects by hand. (WS-1.1)
- New code goes into the existing layer projects; UI text goes in `src/SayWhat.App/Resources/Strings.resx`. (WS-1.1, WS-2.1)
- xUnit v3 console output under Microsoft.Testing.Platform is not shown by `dotnet test`; write measurement output to a file named by an env var. The test project is an exe: `SayWhat.Tests.exe -method {Class}.{Method}` runs one test in its own process, for measurements other tests' allocation would disturb. (WS-1.5, WS-1.Integration)
- `DiagnosticsLog` is the only path to the diagnostics file: privacy filtering of entries belongs there, not in its callers. (WS-2.Integration)
- xUnit v3 conditional skips need `Skip` (message) together with `SkipUnless` and `SkipType`. (WS-1.2)
- In xUnit v3 tests, pass `TestContext.Current.CancellationToken` to every call that takes a token (xUnit1051); the solution builds with 0 warnings, so keep it there. (WS-2.1)

### Gotchas
- EVE chat log folders hold tens of thousands of files and each open costs ~5–30 ms: never open every file; filter by file name first, then read headers. (WS-1.2)
- EVE Local log chat lines start with U+FEFF after the UTF-16 BOM decode; trim it before testing for `[`. (WS-1.5)
- SDE tables come from `https://sde.evetech.net/tranquility/latest/{table}.jsonl` (302 to a dated path); bodies are gzip even though served as `application/jsonl`. (WS-1.5)
- `SdeImporter` enforces minimum row counts (100 ship types, 5000 systems); stubbed SDE tests need `SyntheticSde.Create(120, 5000)`. (WS-1.6)
- SDE `types` records have no `categoryID`; ships are types whose `groupID` is in a `groups` row with `categoryID` 6. (WS-1.5)
- The EVE client holds its chat logs open for writing with write sharing allowed: detect a held log with a read open that denies write sharing, never a write open. (WS-1.2)
- `LogWatcher` lists only files named `{channel}_{yyyyMMdd}_{HHmmss}_{characterId}.txt`; test fixtures must use such names. (WS-2.4)
- `lid.176.ftz` confuses Danish with Norwegian on some full sentences; check a live sample's confidence before fixing it in a test. It reads short all-capitals English as unrelated languages (`WHERE ARE YOU` = ja 0.94), and `Predict` leaves out labels below about 1e-5 and gives none for some short words. App and pipeline stand-ins answer `ru` for Latin text, so a script restriction belongs in `FastTextLanguageDetector`, not `DetectionRunner`. End the text given to `Predict` with `\n` (fastText's end-of-line marker), or short words score wrongly. A line made only of words in `CommonEnglishWords.txt` is English and never reaches the detector: tests that use a stand-in detector need text with a word outside that list. (WS-2.4, WS-2.7)
- Lite from Russian source returns `[[n]]` as `[n]` and often writes numbers as words; expect repair and digit-check failures in live tests. (WS-2.4)
- Adding a package reference also needs `SolutionIntegrationTests` (pinned package set) and `LayerDependencyTests` (which projects may hold packages) updated; never remove or relax a layer rule. (WS-1.3)
- xUnit v3 reuses pool threads: assert "runs off the calling thread" with a blocking fake and an incomplete task, not thread ids. (WS-1.4)
- Disposing an ONNX `InferenceSession` while `Run` is in flight kills the test process (`0xC0000005` or an abort); free models only through `ModelHost` leases. (WS-2.5)
- Tests that use real models or depend on timing go in `SerialTimingCollection`; positive waits for background work use 60 s, because CPU-heavy live tests starve the thread pool. (WS-2.5)
- Process private-bytes measurements are disturbed by parallel tests: put real-allocation checks in `SerialMemoryCollection` and inject `ModelHost`'s `memoryInUse` elsewhere. (WS-2.5)
- ONNX Runtime memory: private bytes step up once after some 15-30 load/dispose cycles, then stay flat (measure leaks after at least 30 warm-up cycles); about 40% of a used Opus-MT model's memory is allocated on its first inference (measure with an inference inside the load). `ModelHost.LoadedBytes` includes models still loading and is not the process footprint: read private bytes as well. Turning the CPU memory arena off saves about 450 MB on a pivot pair but roughly halves burst translation speed; memory pattern has no measurable effect. (WS-2.5, WS-2.Integration)
- A test with a short request timeout must not assume the model loads inside it: load first, or repeat until inference has started. (WS-2.5)
- A test cache filled by download must be safe for parallel callers; a fresh worktree starts with it empty. (WS-2.5)
- A `RunOptions.Terminate` stop surfaces as `OnnxRuntimeException`; convert it to `OperationCanceledException` when the token is cancelled. `Task.Run(...).WaitAsync(token)` returns before the task releases what it claimed: await cancellable claims (model leases) directly. (WS-2.5, WS-2.Integration)
- A new `CancellationToken` overload raises xUnit1051 on every existing test call; an explicit interface implementation avoids that on the concrete type. (WS-2.5)
- A crashed test process leaves a dump in `%LOCALAPPDATA%/CrashDumps` and a .NET fatal stack in the `dotnet test` output. (WS-2.5)
- Opus-MT timings vary 5-20x on a busy or OneDrive-synced disk; measure on a quiet machine. (WS-1.4)
- The Lite engine uses a published direct pair before pivoting; to exercise a pivot pick a pair with no published model (e.g. `ko` to `de`). (WS-1.Integration)
- `Environment.SpecialFolder.MyDocuments` ignores `USERPROFILE`: to run the host over a temp Documents tree, use `new WindowsEveLogFolder(() => tempRoot)` with `HostRun`, not the `run` command. (WS-1.Integration)
- `SayWhat.exe` always uses the real data locations: tests compose `AppStartup` with a temporary `WindowsDataLocations` and never launch the exe. To measure the whole app, add `MainWindowComposition` and `SessionWiring`, and hold the fake EVE log open for writing so the pilot is listed. (WS-2.1, WS-2.Integration)
- On Windows a file SQLite has open cannot be replaced by `File.Move(overwrite)`: read `reference.db` only through `ReferenceDatabase`, which holds `ReferenceFileGate`. (WS-2.3)
- Model downloads are composed once in `SayWhat.Engines.ModelServices`; check them against the real publishers with `SAYWHAT_LIVE_DOWNLOADS=1` and `SAYWHAT_LIVE_REPORT={file}` on `ModelServicesLiveTests`, and the whole first run with `Live_FreshFolderFirstRunReachesTranslatedLines`. (WS-2.3, WS-2.7)
- State database steps are numbered by list position: when parallel work streams each add one, a development `state.db` written before the merge by the later-numbered branch stops opening; delete it. (WS-2.2)
- `SessionLineStore.Changed` is asynchronous: await `FlushAsync` before asserting on events or finishing a consumer, never inside a `Changed` handler. (WS-2.6)
- To test a failed write on Windows hold the file open: `FileShare.None` fails an append; `FileShare.ReadWrite` lets appends through but fails `File.Move(overwrite)`. For the same reason, never poll a SayWhat log while its session runs: a failed rewrite is not retried until the next line, so wait on `SessionLogger.Rewrites`, then read the file. (WS-2.6, WS-2.Integration)
- `TranslationQueue.DisposeAsync` fails unfinished lines instead of draining; in a test, wait for final line states or `Completed` before disposing. A `TimeProvider` timer on Windows can fire a few ms early or late: check deadlines where work is dispatched, and test expiry with a controlled clock. (WS-2.6)
- Lines in a short-download hold are not in `SessionLineStore`: dispose `PipelineFront` (or call `ReleaseHeld`) before `store.FailPending`. (WS-2.6)
- `DownloadManager` accepts only the publisher hosts; a stubbed download in a test must use one of their URLs; `SessionIntegrationTests` shows the real `ModelServices` composed offline. With model files missing and no stub, `ModelServices.Start()` downloads for real unless the `low-disk` flag is set; app tests stub through `SessionWiringDoubles`, which calls the constructor by reflection with a fixed argument count, so a new parameter fails at run time, not at build. (WS-2.6, WS-2.7)

### Dependencies
- `Microsoft.ML.OnnxRuntime` has telemetry on by default: create sessions only through `OnnxSessions.Create`, which turns it off first (`OnnxTelemetryTests` fails otherwise). That does not cover events from environment creation, and a Windows ETW enable notification turns telemetry back on. Check every new native dependency for telemetry. (WS-2.Integration)
- Inspect a NuGet package without a build: download `https://api.nuget.org/v3-flatcontainer/{id}/{version}/{id}.{version}.nupkg` and open it as a zip. (WS-1.3)
- `Microsoft.Data.Sqlite` 10.0.x depends on `SQLitePCLRaw` 2.1.13, not the 3.0.x line; pin only `Microsoft.Data.Sqlite` and let the bundle resolve. (WS-1.5)
