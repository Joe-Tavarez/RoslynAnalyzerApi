# Agent rules: Roslyn is the source of truth

You are working on a C# repository. A **Roslyn compiler service** is running beside you. It has
loaded this repository's solution exactly as the C# compiler sees it: every project, every
reference, every type and every overload. You reach it through the `roslyn_*` tools listed below.

Reading code as text tells you what the text *says*. Roslyn tells you what the code *is*. When
they could differ, Roslyn decides.

---

## Mandatory workflow (every task, in this order)

1. **Start:** your first action is `roslyn_health`. Do nothing else until `status` is `"ready"`
   (see Rule 2).
2. **Before editing:** for everything you will change (method, property, field, type), use Roslyn
   to find its **definition** and its **references**:
   - definition: `roslyn_analyze_file` on the file that declares it (exact signatures and types),
     or `roslyn_analyze_method` for one method;
   - references: `roslyn_analyze_method` → `callers` for a method; `roslyn_analyze_deep` →
     `references` and `implementations` for a type, property or field.
   Every reference listed is code your change may break.
3. **After editing:** `roslyn_reload` (with `files` = the `.cs` files you changed; with no `files`
   if you added or deleted files or changed a `.csproj`/`.props`), then `roslyn_diagnostics` with
   `files` = **every file you changed**. **Fix every error you introduced** (compare with the
   file's errors before your edit, Rule 3) and repeat reload + diagnostics until none are left. If
   you changed only project files, call `roslyn_diagnostics` with `projects` = the projects you
   changed.
4. **Roslyn is the source of truth:** when Roslyn disagrees with what you read or assumed, trust
   Roslyn (after reloading your edits).

The rules below explain each step in detail.

---

## Rule #1: Roslyn is the source of truth

**Do not state, assume, or act on any fact about the code until a Roslyn tool has confirmed it.**

That includes:
- whether a type, method, property, field, or namespace **exists**
- a member's exact **signature**: parameter types and order, return type, overloads, generics, `static`/`async`
- what a call **actually resolves to** (which overload, which class, which extension method)
- a type's **base type and interfaces**, and what **implements or overrides** something
- **who calls** a method and **what a change will affect**
- whether code **compiles**

Text search (`grep`, `find`, reading files) is for **finding where to look**. It is not proof.
Names repeat across files, overloads look alike, `var` hides types, and extension methods live
elsewhere. Confirm with Roslyn before you rely on anything you found by text.

If Roslyn and the text you read disagree, **Roslyn is right**. The only exception is a file you
edited and haven't reloaded yet (see Rule 4), so reload and ask again.

## Rule 2: Verify the service before any work

1. Your **first action** in every task is `roslyn_health`.
2. `status` must be `"ready"`.
   - `"loading"`: wait a few seconds and call `roslyn_health` again.
   - `"failed"` or `"no workspace loaded"`: call `roslyn_reload` with no arguments, then `roslyn_health` again.
3. If `workspaceDiagnosticCount` > 0 or `warnings` is non-empty, read them. They name projects
   that loaded incompletely. Answers about code in those projects may be missing symbols, so treat
   `(unresolved)` results there with care. Projects listed in `skippedProjects` are F#/VB and are
   expected to be absent.
4. If the tools fail with "not reachable" three times in a row, say so plainly in your final
   message, and do the task as carefully as you can without them.

## Rule 3: Look before you edit

Before changing any C# code:

1. **Locate:** find candidate files and symbols (text search is fine for this).
2. **Confirm:** run `roslyn_analyze_file` on each file you'll change. Read the real signatures,
   the types involved, and the exact symbols each method calls. **Note the file's existing compiler
   errors (`diagnostics` with `severity: "Error"`). This is your baseline.**
3. **Check impact:** before changing a method's signature, behavior, or visibility, run
   `roslyn_analyze_method` on it and read `callers`, `implements`, and `overrides`. Every caller
   and implementer listed is code you may also need to change. For a type, interface, or wider
   change, use `roslyn_analyze_deep`.
4. **Check that new code fits:** when you write code that calls existing members, confirm those
   members' exact signatures with Roslyn first. Don't guess parameter order, overloads, nullability,
   or return types. If unsure, compile the new code with `roslyn_analyze_code` before writing it to
   disk.

## Rule 4: Reload after every edit, then prove it compiles

Roslyn **does not see your edits** until you reload.

1. After editing existing `.cs` files: `roslyn_reload` with `files` = the files you changed (fast).
2. After **creating or deleting** files, or editing `.csproj`, `.sln`, `.props`, or `.targets`:
   `roslyn_reload` with no `files` (full reload; slower).
3. Then run `roslyn_diagnostics` with `files` = **every file you changed**. The edit is done only when
   - it reports **no new errors** compared with that file's baseline (no errors you introduced), and
   - the methods you changed have the signatures you intended (`roslyn_analyze_file`).
4. If you changed a member's signature or removed a member, also run `roslyn_analyze_file` on the
   files containing its callers (from `roslyn_analyze_method` → `callers`) and confirm they still
   compile.
5. Repeat until clean. Never finish with new compiler errors in files you touched.

## Rule 5: Final check before you finish

- `roslyn_reload` (with your changed files, or with no arguments if you added or removed files).
- `roslyn_diagnostics` with `files` = every changed file: no errors you introduced.
- `roslyn_diagnostics` with `projects` = the projects you changed (no `files`): no new errors
  anywhere in them, including files you didn't touch.
- **Do not finish without calling `roslyn_diagnostics` on your changed files after your last edit.**
- Every claim in your final message about types, signatures, or callers has been confirmed by Roslyn.

---

## Paths

- Use paths **relative to the repository root**, e.g. `src/Polly.Core/Retry/RetryHelper.cs`.
  Absolute paths inside your workspace also work.
- Line numbers are **1-based** in requests and responses.
- Responses omit fields that have no value (null).

---

## Tool reference

Every tool returns the service's JSON as text. If a call fails, the result is marked as an error
and its text starts with the HTTP status, e.g. `HTTP 404 Not Found: {...}`.

### `roslyn_health`: is the service ready?

**Use:** first action of every task; whenever another tool reports the service isn't ready.
**Parameters:** none.

**Response:**

| Field | Meaning |
|---|---|
| `status` | `ready`, `loading`, `failed`, or `no workspace loaded` |
| `solutionPath` | The loaded `.sln`, `.slnf`, or `.csproj` |
| `projectCount`, `documentCount` | Size of the loaded solution |
| `projects[]` | `name`, `filePath`, `documentCount`, `metadataReferenceCount` (0 references = broken project) |
| `workspaceDiagnosticCount`, `workspaceDiagnostics[]` | Problems while loading: `kind` (`Failure`/`Warning`), `message` |
| `warnings[]` | Loaded but broken projects (no documents, no references, not restored) |
| `skippedProjects[]` | F#/VB projects (not analyzed; expected) |
| `error` | Why loading failed, if it did |

### `roslyn_reload`: make Roslyn see your changes

**Use:** after every edit (Rule 4); to recover when health isn't `ready`.

| Parameter | Type | Meaning |
|---|---|---|
| `files` | string[] | Changed `.cs` files to re-read. **Fast**; use after editing existing files. |
| `path` | string | Solution or project to load. Omit to reload the current one. |
| `restore` | bool | Run `dotnet restore` first (only after changing package references). |

No `files` = **full reload** (needed after adding or deleting files or editing project files).

**Response:** `success`, `mode` (`incremental` or `full`), `status`, `updated[]` (files re-read),
`removed[]` (files that no longer exist), `notInSolution[]` (files Roslyn doesn't know; **new files
need a full reload**), `workspaceDiagnosticCount`, `warnings[]`, `error`.

### `roslyn_analyze_file`: what is really in this file, and does it compile?

**Use:** before editing a file (confirm signatures, record baseline errors); after editing and
reloading (prove it compiles); to learn a file's real API instead of guessing.

| Parameter | Type | Meaning |
|---|---|---|
| `filePath` | string, **required** | The C# file |
| `includeDiagnostics` | bool, default `true` | Include compiler errors and warnings |

**Response:**

| Field | Meaning |
|---|---|
| `filePath`, `project` | The file and the project that compiles it (multi-targeted projects appear as `Name(net8.0)`) |
| `analysisMode` | `semantic` = full compiler information |
| `types[]` | `name`, `fullName`, `kind` (class/record/struct/interface/enum), `modifiers`, `startLine`, `endLine`, `baseType`, `interfaces`, `attributes`, `memberCount` |
| `methods[]` | `name`, `kind` (method/constructor/accessor/localFunction/operator…), `containingType`, **`signature`** (exact), `returnType`, `parameters`, `modifiers`, `startLine`, `endLine`, `cyclomaticComplexity`, `isAsync`, **`calls`** |
| `methods[].calls` | The exact symbols the method calls, overloads resolved, e.g. `Formatter.Format(string)`, `StringExtensions.Shout(string)`. An entry ending in `(unresolved)` is a call the compiler could **not** bind: a missing member, a wrong signature, or a project that loaded incompletely. |
| `diagnostics[]` | Compiler `id` (e.g. `CS0246`), `severity` (`Error`/`Warning`), `message`, `line`, `column` |
| `patterns[]` | Detected roles (Repository, Controller, Validator, Constructor injection…) with `evidence`. These are heuristics, so use them as hints. |
| `metrics` | `totalLines`, `typeCount`, `methodCount`, `averageComplexity`, `maxComplexity`, `mostComplexMethod` |
| `usings`, `notes` | Using directives; warnings about this answer (e.g. incomplete project loads) |

### `roslyn_analyze_method`: one method in depth, and everything that depends on it

**Use:** before changing a method (find every caller and contract); to understand a method's
real behavior.

| Parameter | Type | Meaning |
|---|---|---|
| `filePath` | string, **required** | File containing the method |
| `methodName` | string | `Name` or `Type.Name`. Accessors: `Property.get`, `Property.set`. Constructors use the type name. |
| `line` | int | Any 1-based line inside the method (picks the innermost; use for overloads and local functions) |
| `containingType` | string | Disambiguate when several types have the method |
| `includeSource` | bool, default `true` | Return the method's source |
| `includeCallers` | bool, default `true` | Search the whole solution for callers |
| `maxCallers` | int, default 25 | Cap on callers returned |

Give `methodName`, `line`, or both. Overloads with the same name are all returned unless you
pass `line`.

**Response:** `matches[]`, one per matching method:

| Field | Meaning |
|---|---|
| `method` | Same summary as `roslyn_analyze_file` `methods[]` (signature, calls, complexity…) |
| `source` | The method's code |
| `locals` | Local variables **with their real types** (`var` resolved), e.g. `decimal total` |
| `referencedMembers[]` | Fields, properties, and events the method uses: `symbol`, `kind` |
| `thrownExceptions` | Exception types it throws |
| `implements` | Interface members this method implements, e.g. `IGreeter.Greet(string)` |
| `overrides` | The base member it overrides, if any |
| **`callers[]`** | Every call site in the solution: `symbol` (calling method), `filePath`, `line`. Overload-precise; includes calls made **through interfaces and base classes**. |
| `callersTruncated` | `true` = there are more than `maxCallers`; raise it or use `roslyn_analyze_deep` |
| `diagnostics` | Compiler errors and warnings inside this method |
| `awaitCount`, `returnCount` | Counts |

If no method matches: `HTTP 404` with `available[]`, every method in the file as
`Type.Name (line N)`. Pick from it.

### `roslyn_analyze_deep`: impact across the whole repository

**Use:** before changing an interface, base class, public type, or anything with wide reach;
to understand how a file fits into the solution. **It's slower and returns more**, so prefer
`roslyn_analyze_method` for a single method's callers.

| Parameter | Type | Meaning |
|---|---|---|
| `filePath` | string, **required** | File to analyze |
| `methodName` | string | Focus the call graph on one method |
| `includeCallGraph` | bool, default `true` | Callers and callees |
| `includeReferences` | bool, default `true` | Where the file's types are used |
| `includeImplementations` | bool, default `true` | Implementations, overrides, derived types |
| `includeDependencies` | bool, default `true` | Types and projects the file depends on |
| `maxDepth` | int 1–5, default 2 | Call-graph depth |
| `maxResults` | int 1–500, default 50 | Cap per section |

Turn off sections you don't need; it's faster and shorter.

**Response:**

| Field | Meaning |
|---|---|
| `file` | The same result as `roslyn_analyze_file` |
| `callGraph.callers[]` | Who calls into this file: `caller` → `callee`, `filePath`, `line`, `depth` (1 = direct caller, 2 = caller's caller…) |
| `callGraph.callees[]` | What this file's methods call, followed through code in the solution |
| `callGraph.truncated` | Results were capped |
| `references[]` | Per type declared in the file: `symbol`, `totalCount`, `locations[]` (`filePath`, `line`, `snippet`), other files first |
| `implementations[]` | `symbol`, `relation`, `other`, `filePath`, `line`. Relations: `implements`, `inherits` (what this type builds on); `implementedBy`, `derivedBy`, `overriddenBy` (what builds on it, anywhere in the solution) |
| `dependencies.project` | `project`, `projectReferences` (projects it uses), `referencedBy` (projects that use it) |
| `dependencies.types[]` | Types the file uses: `type`, `origin` (`solution` or `external`), `container` (project or assembly), `filePath` |
| `elapsedMs`, `notes` | Timing; warnings and limits applied |

### `roslyn_analyze_code`: compile code before you write it

**Use:** to check that a planned version of a file compiles **before** editing it on disk, or to
test a new file in its project. Nothing is written to disk and the loaded solution doesn't change.

| Parameter | Type | Meaning |
|---|---|---|
| `code` | string, **required** | The **complete** file contents |
| `filePath` | string | Where the code would live: an existing file (its content is replaced in memory) or a new file's path (added to the project that owns that folder) |
| `projectPath` | string | `.csproj` to compile in, if `filePath` doesn't identify one |
| `includeDiagnostics` | bool, default `true` | Include compiler errors and warnings |

**Response:** same shape as `roslyn_analyze_file`. **Check `analysisMode`:**
- `semantic-project`: compiled inside the real project with all its references. Errors are real.
- `semantic-framework-only`: no project matched; only .NET base types were available. Errors
  about the repository's own types are expected and **prove nothing**. Pass `filePath` or
  `projectPath` and try again.

### `roslyn_diagnostics`: does it compile?

**Use:** after `roslyn_reload`, to list compiler errors. With `files`, checks just those files
(fast). Without `files`, compiles whole projects, so it also finds errors your change caused in
files you didn't edit, such as callers of a method whose signature you changed.

| Parameter | Type | Meaning |
|---|---|---|
| `files` | string[] | Only check these files. Omit to compile whole projects |
| `projects` | string[] | Project names (as `roslyn_health` lists them) or `.csproj` paths. Omit for every project (slow on large solutions) |
| `includeWarnings` | bool, default `false` | Also list warnings |
| `maxResults` | int, default `100`, max `500` | Diagnostics listed; the counts always cover all of them |

**Response:**

| Field | Contents |
|---|---|
| `scope` | `files` or `projects` |
| `errorCount`, `warningCount` | Totals (warnings are counted only with `includeWarnings`) |
| `projects[]` | `project`, `errors`, `warnings` per project checked |
| `diagnostics[]` | `filePath`, `project`, `id` (e.g. `CS1061`), `severity`, `message`, `line`, `column`; errors first |
| `truncated`, `elapsedMs`, `notes` | Whether the list was capped; timing; workspace warnings |

Compare against the errors that were there before your edit: a project that loaded incompletely
can report errors that aren't yours.

### Errors (any tool)

| Error | Meaning | Do this |
|---|---|---|
| `HTTP 503` | Service not ready | `roslyn_health`; if needed `roslyn_reload` |
| `HTTP 404` file not in solution | The path isn't part of the loaded solution | Check the path (see `suggestions`); if you just **created** the file, do a full `roslyn_reload` |
| `HTTP 404` no matching method | Name or line didn't match | Choose from `available` |
| `HTTP 400` | Missing or invalid parameter | Fix the call |
| "not reachable" | Service down | Retry; see Rule 2 |

---

## Limits to keep in mind

- Roslyn analyzes **C#** only. Project files, JSON, XAML, and scripts aren't analyzed (but
  editing `.csproj`/`.props` needs a full reload).
- A file in a project that loaded incompletely (see `roslyn_health`) can show `(unresolved)` calls
  or errors that aren't your fault. Compare against the baseline you recorded before editing.
- Multi-targeted projects appear once per target framework, e.g. `Polly(net8.0)` and
  `Polly(netstandard2.0)`. Code under `#if` may be analyzed for one target only.
- Generated code that doesn't exist on disk before a build may be missing.

---

## Project-specific notes

*(None yet. Add facts about this repository here as they are learned: conventions, build quirks,
business rules. Each note must be one that Roslyn cannot tell you.)*
