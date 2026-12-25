# SandboxWindow · FE2 integration (standalone)

The window is intentionally **not** wired into MainWindow, App, room automation or model tools. It needs the final tested Flux.Core.Sandbox sources from SANDBOX_CONTRACT.md. No new dependency, runtime installer, network call or host fallback.

Use from a trusted, explicit desktop UI action:

~~~csharp
// Retain/own window only if desired. Each window owns a single ephemeral job.
// User-proposed command/inputs are optional, editable until separately confirmed.
var window = new SandboxWindow(english: UiText.Instance.Language == UiLanguage.English);
await window.ShowDialog(owner);
~~~

UiText is an integration dependency for the caller only (not the standalone window). The language bool is captured when opening; close/reopen the window to change chrome when no operation runs. Raw model/command/file paths and backend error details remain unchanged. New UI is Korean/English; no global settings change.

If the user has chosen a specific project folder and prepared generation and validation plans, prepopulate without creating the job:

~~~csharp
var proposal = new SandboxProposal(generationSpec, validationSpec, selectedInputs, userChosenProjectFolder);
var window = new SandboxWindow(proposal: proposal, english: isEnglish);
await window.ShowDialog(owner);
~~~

A suggested project folder remains **unselected** until the person explicitly clicks the corresponding button after validation; alternatively select an existing directory using the folder dialog. Never supply a destination obtained from untrusted model text or choose it on the user's behalf. Plans and input lists are not permissions.

Workflow and boundaries:
- Display known CLI presence, OS compatibility and actual unknown engine/image readiness; no command is run during discovery. If CLI missing, stage/run buttons disabled, with reason. Docker and Linux-native Podman only, as core supports.
- Each stage has a separate modal review + unchecked consent checkbox + affirmative click. Stage copies only chosen inputs; no execution. Generate and validate approvals use the exact respective fingerprint and input manifest. A validated result means the explicit validation command succeeded, not guaranteed correctness or security.
- Candidate output checks show relative path, type, size and full SHA-256. A bounded paginated read-only viewer uses core's hash-verifying ReadCandidatePreview (all pages must be opened before marking reviewed). Candidate checkbox selection + per-file review at that hash + successful validation + selected destination gate promotion. The final modal lists exact selected files/manifest/fingerprint/destination. Core re-verifies and copies new files only. No overwrite, automatic build, script execution, or container fallback.
- One ephemeral job per window. Close when not busy. Closing leaves private staging outputs as documented by core; reopening does not resume earlier approvals. Cancel requests wait for actual core state rather than declaring immediate stop. Core's partial promotion paths are shown. No polling or idle model calls.

Testing: Pass a deterministic core workflow fake runner plus injected CLI-discovery delegate **only in tests**; never accept executable/CLI-discovery callbacks from plugins/models. The window's public constructor is for trusted application code. The UI creates consent records only after explicit UI acknowledgement. Tests should exercise staged → generated → validated → selected reviewed files → promotion in a temporary directory, and missing runtime without executing/pulling any image. Keep actual user projects untouched.


## Verified in cloud (2026-12-23)

- Exact SandboxWindow.cs with final Sandbox core sources compiled on .NET 8 / Avalonia 11.3.24: **0 errors, 0 warnings**.
- Avalonia headless smoke tested the actual window, modal approval checkboxes, missing-runtime gating, stage/decline behavior, separate generate/validate approvals, candidate SHA review, destination selection, selected-output promotion and decline/no-write behavior. Synthetic fake runner called exactly once for generation and once for validation; approved text copied to an isolated temporary test destination only. All smoke assertions passed.
- No actual Docker/Podman process, daemon, image, package installation or host alternative was used. Native Windows/macOS rendering, installed runtime and real container operation are not verified. MainWindow integration and live language changes while the modal is open are not implemented in this package.
