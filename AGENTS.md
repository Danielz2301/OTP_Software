# AGENTS.md — Skill Coordination & Project Rules (`OTP_Software`)

This repository coordinates **4 installed skill suites** (`superpowers`, `ponytail`, `caveman`, `code-reviewer`) on Google Antigravity (`agy`). Project rules in this file take precedence when resolving overlaps between skills.

---

## 1. Role of Each Skill Suite

| Suite | Primary Responsibility | Key Skills |
| :--- | :--- | :--- |
| **`superpowers`** | Engineering process gates, specs/plans, debugging, TDD, branch/worktree lifecycle, completion verification | `using-superpowers`, `brainstorming`, `writing-plans`, `executing-plans`, `subagent-driven-development`, `systematic-debugging`, `test-driven-development`, `verification-before-completion`, `using-git-worktrees`, `finishing-a-development-branch` |
| **`ponytail`** | Minimal complete diff (`full` level default), YAGNI, caller impact check, dead-code/bloat audit, `shortcut:` debt tracking | `ponytail`, `ponytail-audit`, `ponytail-review`, `ponytail-debt` |
| **`caveman`** | Token-compressed responses, terse Conventional Commits, compressed subagent handoffs | `caveman`, `cavecrew`, `caveman-commit`, `caveman-review`, `caveman-compress` |
| **`code-reviewer`** | Verified pre-merge/pre-completion bug hunting with concrete failure scenarios and severity ranking | `code-reviewer` |

---

## 2. Workflow Routing & Conflict Resolution

### A. Task Sizing (`superpowers` × `ponytail`)
- **Surgical Task / Clear Bugfix (≤ 2 files, unambiguous requirement)**:
  - Skip `brainstorming` and `writing-plans`.
  - Bugfixes MUST follow `systematic-debugging` (root cause first) + `ponytail` caller grep (check every caller before editing shared code) + `test-driven-development` (red-green regression test) + `verification-before-completion`.
- **Feature / Cross-Layer Change (3+ files or open design trade-offs)**:
  - Follow `brainstorming` → save approved spec to `docs/superpowers/specs/YYYY-MM-DD-<topic>-design.md` → `writing-plans` (`docs/superpowers/plans/YYYY-MM-DD-<topic>.md`) → `using-git-worktrees` (when isolation is needed, under `.worktrees/`) → `subagent-driven-development` or `executing-plans`.
  - Apply `ponytail` inside every spec and plan: smallest complete solution, zero unrequested options/wrappers/abstractions/dependencies, reuse existing `OTPSoftware.Core` / `OTPSoftware.App` patterns.

### B. Review Routing (`code-reviewer` × `ponytail-review` × `caveman-review`)
- **Default Pre-Merge / Task Gate** (`requesting-code-review`, `/code-reviewer`, "review this"):
  - Run `code-reviewer` as primary gate (verify every candidate against surrounding code, prove concrete failure scenario, rank `Critical` / `High` / `Medium` / `Low` / `Nits`), incorporating `ponytail` lean checks (dead code, unnecessary lines, missing edge-case test).
- **Whole-Repo Bloat / Quality Audit**:
  - Run `ponytail-audit` (and `ponytail-debt` to inspect `shortcut: <limit>, <when to upgrade>` comments).
- **Fast PR Comment / Token-Tight Inline Diff Check**:
  - Run `caveman-review` (`file:L<line>: <severity>: <problem>. <fix>.`).
- **Handling Review Feedback**:
  - Follow `receiving-code-review`: verify technical validity against codebase before applying changes; never implement blindly.

### C. Communication & Closing Format (`caveman` × `ponytail` × `brainstorming`)
- **Voice**: Follow `caveman` rules in the user's language (answer first, ≤ 20 words/sentence, no pleasantries/hedging, code/commands/paths/numbers verbatim, clickable `[basename](file:///...)` links).
- **Auto-Clarity Override**: Switch to clear plain prose for `brainstorming` user questions, security warnings, irreversible actions, or multi-step order where fragments risk ambiguity; resume `caveman` afterward.
- **Technical Footer**: On coding/fix/review replies, keep `ponytail`'s end note compressed to 1–2 terse lines (`Skipped / Not checked:` and `Risk:`).
- **Docs, Specs, Plans, Code & Commits**: Always write normal, clear prose in code comments, specs, plans, and docs. Format commit messages via `caveman-commit` (`<type>(<scope>): <imperative summary>`, ≤ 50–72 chars).

### D. Antigravity CLI Tool & Subagent Mapping (`superpowers` × `cavecrew`)
- **Checklists & Progress**: Use `update_steps` for live 3–12 step turn checklists and markdown artifacts in `<appDataDir>\brain\<conversation-id>` for persistent multi-task tracking. Never use `manage_task` as a todo list (`manage_task` controls background processes).
- **Compressed Subagents (`cavecrew` contracts over `invoke_subagent`)**:
  - *Locate / Scout (`cavecrew-investigator`)*: `invoke_subagent(TypeName: "research")` — brief with exact workspace path and require compressed output (`<Header>:\n- path:line — \`symbol\` — short note\ntotals: <counts>.` or `No match.`). Always spot-check `No match.` claims before acting.
  - *Surgical Edit (`cavecrew-builder`, ≤ 2 known files)* or *Plan Task Implementer*: `invoke_subagent(TypeName: "self", Workspace: "inherit" | "share")` — require `<path:line-range> — <change ≤10 words>.\nverified: ...`. Do not delegate 3+ file refactors to `cavecrew-builder`.
  - *Diff Scout (`cavecrew-reviewer`)*: `invoke_subagent(TypeName: "research")` — require `path:line: <emoji> <severity>: <problem>. <fix>.` sorted by file and line.
- **Git Hygiene**: Keep Git configuration strictly repo-local (`git -C <repo> config ...`); never mutate `--global` Git config.

---

## 3. `OTP_Software` Architecture & Non-Negotiable Invariants

1. **Tech Stack & Verification Gate (`verification-before-completion`)**:
   - `.NET 10` (`net10.0-windows`, WPF MVVM, C# 14) across `src/OTPSoftware.Core`, `src/OTPSoftware.App`, and `tests/OTPSoftware.Tests`.
   - Before claiming any code change builds, passes, or is complete, run and verify exit code `0` in the current turn:
     ```powershell
     dotnet build OTPSoftware.sln --nologo
     dotnet test OTPSoftware.sln --nologo
     ```
   - When modifying startup, DI wiring, or XAML resources, also verify headless startup:
     ```powershell
     dotnet run --project src/OTPSoftware.App/OTPSoftware.App.csproj -c Release -- --validate-startup
     ```
2. **Layer Separation**:
   - `OTPSoftware.Core` must remain UI-framework-agnostic (no WPF/`System.Windows` references). WPF controls, `Dispatcher`, and dialogs belong strictly in `OTPSoftware.App`.
3. **Security & Trust Boundaries (`SecurityPathValidator` & `ExportService`)**:
   - Never weaken or bypass `SecurityPathValidator` (`IsTrustedLogPath`, `IsTrustedFactoryPath`, `IsPathWithinOrEqualRoot`, traversal/device-namespace/external-UNC blocks) across log readers, `AoiDefectDictionaryService`, or `CameraImageService`, and keep SMB TCP-445 circuit-breaker timeouts intact.
   - Preserve OWASP CSV formula-injection sanitization in `ExportService`.
4. **200k–500k Scale, Memory & Thread Safety**:
   - Preserve `VirtualizingDisplayRowList` (`2,048`-row LRU cache) and `Freeze()` on all `Brush`/`Pen`/`Geometry` resources in `AoiSpatialMapCanvas`, `ChartCanvasRenderer`, and `HexToFrozenBrushConverter`.
   - Preserve background `Task.Run` offloading thresholds (`AllUnits.Count > 5,000` filtering, `scopeUnits.Count > 2,000` statistics, `16 MB` per-tick realtime tail cap) and never mutate WPF-bound collections off the UI `Dispatcher`.
5. **SQLite & Runtime State Hygiene**:
   - Route all SQLite writes through `HistoryPersistenceCoordinator` (`SqliteHistoryStore` WAL mode) and use `TimeProvider` instead of raw `DateTime.Now` in testable services.
   - Never stage or commit local runtime state (`config/user-state.json`, `data/`, `logs/`, `exports/`, `.worktrees/`).
6. **Localization Parity**:
   - Every user-facing string key added or changed in `LocalizationService` must maintain 100% parity across English (`en`), Vietnamese (`vi`), and Chinese (`zh`).
