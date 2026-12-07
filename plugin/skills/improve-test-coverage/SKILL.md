---
name: improve-test-coverage
description: "Iteratively write .NET unit tests until every file in scope reaches 80% line and branch coverage. USE FOR: autonomously running tests, finding gaps, writing targeted tests, and repeating until every file is at 80% or plateaus. Uses the dotnet-coverage-mcp MCP tools get_source_files, run_tests_with_coverage, get_coverage_gaps, get_coverage_diff, append_test_code and cleanup_session (plus get_file_coverage, get_uncovered_branches, get_coverage_summary for drill-down). Uses smart batching by line budget — small files grouped, large files solo. DO NOT USE FOR: just running tests without writing new ones (use run-coverage), inspecting a single method (use analyze-coverage-gaps)."
---

# Improve Test Coverage Iteratively

Autonomously run tests, identify coverage gaps, write targeted unit tests, and repeat until both line and branch coverage reach 80% or no further improvement is possible.

## When to Use
- User asks to "improve coverage", "get to 80% coverage", or "write tests for X"
- Starting an automated coverage improvement session for a class or project
- Coverage is below 80% and the user wants tests written automatically

## When Not to Use
- User only wants a coverage report without writing tests — use `run-coverage`
- User wants to inspect a specific method's branches only — use `analyze-coverage-gaps`
- Project has no existing test file to append to (create one first)

## Inputs

| Input | Required | Description |
|-------|----------|-------------|
| `sourcePath` | Yes | Scope target: a `.cs` file, a folder, or a `.csproj` project |
| `testProjectPath` | Yes | Full path to the `.csproj` test project |
| `filter` | No | Test filter. Omit to run every test (the usual choice for batch/folder/project scope), or pass a namespace or class name to narrow the run |
| `lineBudget` | No | Max total lines per batch (default: 300). Small files get grouped, large files run solo |
| `workingDir` | No | Working directory; defaults to project directory |
| `testStrategy` | No | `unit-first` (default) or `integration-first`. See [Test strategy](#test-strategy) |
| `includeClass` | No | Do NOT pass this in the iterative workflow. It scopes coverage to a single class and would skew batch-level numbers. Only used by `run-coverage` for single-class reports. |

## Test strategy

- **`unit-first`** (default): unit tests with every injected dependency mocked (`scaffold-test-files` → `references/unit.md`). Classes that `describe_test_target` marks `integration` (a `DbContext` dependency, a hosted service) get integration tests.
- **`integration-first`**: for each batch,
  1. Write integration tests first, to `testFiles.integration`: the class and your own classes it calls run for real (registered through the app's `AddXxx()` extensions), EF Core runs on SQLite in-memory, and only external services are mocked (`references/integration.md`). Controllers are created with `ActivatorUtilities.CreateInstance<TController>(scope.ServiceProvider)`, or through `WebApplicationFactory<Program>` when the app's host starts in tests.
  2. Run coverage and get the gaps (Steps 1–2). Files the integration tests already brought to 80% are done.
  3. Close each remaining file's gaps with unit tests (Step 4), mostly error and catch branches the integration tests can't reach.

Either way, each test file owns its setup and mocks: no shared factory or base class. The one shared helper allowed is a test authentication handler, when controllers need an authenticated user.

## Rules for every test

- **Never edit production code.** Only test files are written.
- **Only fix tests you wrote in this session.** Every test runs, not just the target's, so `failures` can list tests from any file in the test project. Never edit, remove or retry a test you did not write, whatever file it is in:
  - It failed in the baseline (Step 0): it is pre-existing. List it in the final report as `failing before this session`. Coverage from the passing tests is still valid.
  - It passed in the baseline and fails now: your new tests probably broke it through shared state (a static field, a singleton, a shared database file or connection), or it is flaky. Find which of your tests interferes and fix or remove that one. If none does, list it as `flaky or broken by new tests`.
  - `failures` lists at most 10 tests, and none on Microsoft.Testing.Platform without the TrxReport extension. When the baseline's `failed` count was higher than the tests its `failures` listed, you cannot tell which tests passed in it: treat every test you did not write as pre-existing.
- **A failing test whose code looks wrong:** when the test expects what the method's name, docs or callers imply and the code does something else (a 500 where a missing record should give 404, `.Min()` throwing on an empty list), do not change the assertion to match the code. Remove the test, mark the method blocked as `possible bug: <one line>`, and list it in the final report.
- **An error that mentions SQLite** (`SQLite Error 1: ...`, `SQLite does not support ...`) is a limit of the test database, not a test bug: do not retry. Take the next step of the database fallback in `references/integration.md`, or mark the method blocked.
- **Methods that need SQL Server** (stored procedures or raw SQL through `SqlConnection`/`SqlCommand`, `FromSqlRaw`, `ExecuteSqlRaw`, `SqlQuery`): do not write tests for them. List each in the final report with the reason, e.g. `OrderRepository.GetMonthlyTotalsAsync: executes SQL Server stored procedures via SqlConnection/FromSqlRaw, not testable without a live SQL Server`.
- **Methods that write to the database:** assert the response, then read the database through a new scope (or `AsNoTracking()`) and assert what was saved. Reading through the same context returns its tracked objects and hides a missing `SaveChanges`.

## Workflow

### Step 0: Setup and discover scope
1. Call `get_source_files` with `sourcePath` and `lineBudget` to get:
   - `batches` — files grouped by line budget (small files together, large files solo), each file carrying its `lines` and `methodCount` metadata
   - `batchCount` — how many cycles to expect. At most 10 batches come back per call: when `moreBatches` is above 0, call `get_source_files` again with `skipBatches` = the number of batches received so far once you reach the end of them (the batches are the same on every call)
   - `excluded` — files that are **not** targets: entry points (`Program.cs`), DI registration, generated code, data-only models, and test projects (a sample; `excludedByKind` counts all of them). Do not write tests for them and do not count them toward the 80% goal. If the user insists on one of them, pass it to `get_source_files` by path; named files are always kept

Example response:
```json
{
  "scope": "folder",
  "totalFiles": 18,
  "totalLines": 4200,
  "lineBudget": 300,
  "batchCount": 8,
  "batches": [
    [{"path": "SmallA.cs", "lines": 80}, {"path": "SmallB.cs", "lines": 120}, {"path": "SmallC.cs", "lines": 90}],
    [{"path": "BigService.cs", "lines": 920}]
  ],
  "moreBatches": 0,
  "excludedCount": 3,
  "excludedByKind": {"entryPoint": 1, "model": 2}
}
```

2. Call `get_test_environment` once for the test project and write every test in that stack: its `conventions` give the exact attributes for tests, data-driven cases, setup and teardown, and `mocking` / `assertions` name the libraries to use. Read its `warnings` (e.g. no coverage collector) before the first run
3. Before writing any test, call `run_tests_with_coverage` once with the `filter` Step 1 will use (none by default): the baseline. Note its `failed` count and the tests in its `failures`: they are pre-existing (see [Rules](#rules-for-every-test)). Then:
   - `noTestsMatched` with no filter: the project has no tests yet, so nothing is pre-existing. Carry on.
   - `projectBusy`: run it again.
   - Any other error (`buildError`, `testRunAborted`, `noCoverage`, `missingExtension`, `timeout`): stop and tell the user what failed. No coverage can be measured until it is fixed, and fixing code you did not write is not this task.
   - If the first batch's Step 0.5 writes no code, use the baseline's `coberturaXmlPath` for its Step 2 instead of running Step 1.

### Step 0.5: Per-batch setup (repeat for each batch)
For each file in the current batch:
1. Call `describe_test_target` on the source file: constructor dependencies with how to provide each (mock, `NullLogger`, `Options.Create`, real instance for sealed/concrete classes, SQLite for a `DbContext`), the methods with their decision points, calls a test can't control, the suggested test type, and any existing test file. Read the source itself only for the methods `get_coverage_gaps` points at
2. Write the class's tests to `testFiles.unit.existing` (or `testFiles.integration.existing`); if it is not set, use `scaffold-test-files` to create `testFiles.unit.fileName` (with `integration-first`, `testFiles.integration.fileName` first). Never put tests for several classes in one new file (`*GapTests.cs`)
3. Write every test in the stack `get_test_environment` gave (Step 0)
4. Verify the test file has per-test setup in that framework's style (xUnit: constructor; NUnit: `[SetUp]`; MSTest: `[TestInitialize]`); add one if missing using `append_test_code`

### Step 1: Run coverage for the batch (ONE test run)
Call `run_tests_with_coverage` with `testProjectPath` and **no filter** (runs every test), or a namespace-level filter.
This runs `dotnet test` **once** and collects coverage across all source files.

Leave `includeClass` unset. It would silently limit collection to a single class and zero out the rest of the batch.

### Step 2: Get the gaps for the whole batch (ONE call)
Call `get_coverage_gaps` with `coberturaXmlPath` and `path` = the batch's file paths, comma-separated (or the folder / `.csproj` for a small scope). The goal is **every file at 80% line and branch**, and the response is organised per file:
- `filesDone` / `done` — files already at target; nothing to do
- `remaining` — files below target, smallest gap first. Each has `linesToCover` / `branchesToCover` (how many more lines / branch outcomes must be covered) and `methods`: the fewest methods that close that file's gap, each with `uncoveredLines` (ranges), `uncoveredBranches`, and `source` (the code around each gap)
- `closesGap: false` — the listed methods alone don't reach the target; there is more to do after them
- `notInReport` — files with no coverage data at all: the test project probably doesn't reference their project. Tell the user; no test can cover them as things stand

Skip methods you marked as blocked (failed 3 times with no improvement). `get_file_coverage` and `get_uncovered_branches` remain available to drill into one file or method.

### Step 3: Read the gaps
Each uncovered branch is a source line with its uncovered conditions, e.g. `condition 23 (jump, 50% covered)`: the `if`/`?:`/`&&` on that line only ever went one way, so write a test for the other outcome. `0% covered` means neither outcome ran (usually the line itself never executed). Read that line in the source to see which input takes the missing path.

### Step 4: Write targeted tests for the batch
With `integration-first`, the first pass of each batch writes integration tests (see [Test strategy](#test-strategy)); this step then closes what is left. For each uncovered branch, write a focused unit test using `append_test_code`:
- Target one specific branch condition per test
- Max 1–3 assertions per test
- Use the framework's data-driven attribute for data variations (xUnit `[Theory]` + `[InlineData]`, NUnit `[TestCase]`, MSTest `[DataRow]`), and separate test methods for different mock setups
- Use `insertAfterAnchor` to place tests after the relevant test class or last test method
- Tests may go to **different test files** across the batch — that's expected

**Test quality rules (strictly enforce):**
- No bulk POCO tests (avoid mass property getter/setter tests with no logic)
- Behavioral focus: test calculations, conditional logic, or external interactions
- Descriptive names: `MethodName_Condition_ExpectedResult` pattern
- Each test must exercise a specific branch, not just increase line count

### Step 4.5: Handle build/compilation errors
If `run_tests_with_coverage` returns a build error after writing tests:
1. Read the error message to identify the file and line number
2. Use your standard file editing tools (Edit, Read) to fix the syntax error in the test file
3. Common causes: missing semicolon, unclosed brace, wrong type name, missing `using` statement
4. After fixing, re-run `run_tests_with_coverage` before continuing
5. If the same test fails to compile 3 times, remove it with Edit and move on to the next uncovered branch

**Do NOT call `append_test_code` to fix errors** — use Edit to surgically fix the broken line instead.

### Step 4.6: Handle failing tests
If `run_tests_with_coverage` returns `errorType: "testsFailed"`, the build succeeded but a test assertion failed:
1. Read `failures` — each entry has the test name, assertion message, and the top frames of the stack in your code
2. Never edit a test you did not write; [Rules](#rules-for-every-test) says what to do with it. Fix each test you wrote (usually a wrong expectation, mock setup or missing seed data) with Edit; do not delete it just to make the run pass. For an integration test, the top frame in your code shows which layer broke. If the code itself looks wrong, or the error mentions SQLite, follow [Rules for every test](#rules-for-every-test) instead
3. The response still carries `coberturaXmlPath`: coverage from the passing tests is valid, so `get_coverage_gaps` works before re-running

If it returns `errorType: "noTestsMatched"`, the `filter` selected nothing. Omit it to run every test, or use a shorter name.

If it returns `errorType: "projectBusy"`, another build, IDE or test host held the project's output files. Your tests are not the cause; run again without changing anything.

If it returns `errorType: "testRunAborted"`, a test crashed or hung the test host and the run stopped part-way. `crash` shows where (the message and frames in your code); without it, the cause is among `unfinishedTests`, which can also list tests that were merely running in parallel. If that test is one you wrote (an unbounded recursion, a wait that never ends, `Environment.Exit`), fix it and run again; otherwise stop and tell the user, as for the baseline. The run's coverage is incomplete, so do not call `get_coverage_gaps` until a run completes.

### Step 5: Re-run and check batch-level progress
Call `run_tests_with_coverage` **once** with the same broad filter.
Call `get_coverage_gaps` again for the batch, and `get_coverage_diff` to see method-level deltas.

### Step 6: Repeat or advance
- **If `filesRemaining` > 0** → return to Step 3 with the new gaps
- **If all files in batch are done OR 3 cycles with no improvement** → move to next batch
- **If all batches complete** → report final coverage summary, including how many files were excluded and why (by kind), each method blocked as a `possible bug`, each test `failing before this session` or `flaky or broken by new tests`, and each method skipped because it needs SQL Server, with its reason. Then go to Step 7

### Step 7: Clean up
Call `cleanup_session` with the project's `workingDir`, plus the same `sessionId` you passed to `run_tests_with_coverage` if you used one. It removes the `TestResults-mcp/` (or `TestResults-{hash}/`) folder and the session state; nothing else deletes them.

## Termination Criteria

| Condition | Action |
|-----------|--------|
| All files in batch at ≥ 80% line AND branch | Batch done — move to next batch |
| No improvement for 3 consecutive cycles in a batch | Batch plateau — move to next batch |
| Method fails 3 times with no gain | Mark as blocked, skip in future cycles |
| Test fails because the code looks wrong | Mark as blocked (`possible bug`), report it |
| Method needs SQL Server | Skip it, report it with the reason |
| Test you did not write fails, and failed in the baseline | Leave it, report it as `failing before this session` |
| Test you did not write fails, and passed in the baseline | Fix or remove the test of yours that breaks it; else report it as `flaky or broken by new tests` |
| Baseline does not build, or a test you did not write crashes the run | Stop, tell the user |
| All batches processed | Session complete — report final state, then `cleanup_session` |

## Performance Notes

- **One `dotnet test` per cycle** — not per file. This is the key optimization.
- `get_coverage_gaps` answers for the whole batch in one call and needs no test run; the report is parsed once and cached
- Small files (< 100 lines) get batched together so AI handles 3–5 at once
- Large files (> lineBudget) get their own batch for focused attention
- Omit `filter` (or use a namespace) for batch/folder/project scope
- Do NOT pass `includeClass` — it restricts coverage collection to one class and would zero out the rest of the batch

## Validation
- [ ] `get_source_files` returned batches grouped by line budget
- [ ] Only one `run_tests_with_coverage` call per cycle (not per file)
- [ ] `get_coverage_gaps` called for the batch after each test run
- [ ] Each test targets a specific uncovered branch (not random line coverage)
- [ ] No bulk POCO/property tests added
- [ ] Files marked done and removed from batch when they hit 80%
- [ ] Final report shows per-file and overall coverage percentages

## Common Pitfalls

| Pitfall | Solution |
|---------|----------|
| Tests compile but coverage doesn't improve | The test may not be reaching the target branch — verify mock setup matches the condition |
| `append_test_code` inserts in wrong location | Pass `targetClass` with the test class name, or a precise `insertAfterAnchor` matching an existing test method signature |
| Plateau after 1–2 cycles | Check if remaining uncovered branches require complex setup (async, private methods, static calls) — mark as blocked |
| Over-testing simple properties | Skip auto-properties with no logic; focus on methods with conditionals |
| Running every test is too slow | Pass a namespace or class name as `filter` |
| Batch too large for AI context | Reduce `lineBudget` (e.g., 200) to get smaller batches |
