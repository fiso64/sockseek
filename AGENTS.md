# Sockseek engineering guidance

Sockseek is a self-hosted homeserver. Remote peers are untrusted; the operator,
configured storage, and ordinary local administration are trusted.

* Code is a liability. Follow KISS and DRY principles. 
* New features should usually be considered against local CLI, remote CLI and the
  UI. Do not let local vs remote CLI and CLI vs webui implementations diverge.
* Handle valid work best effort. Do not reject it because of estimated memory,
  aggregate size, queue depth, or other internal implementation limits. Bound resource
  use where it will be clearly desired, do not over-engineer ahead of time.
  Good example: Introducing pagination for daemon uploads and downloads.
  Bad example: Introducing pagination for user chats without an obvious need.
  * Tangentially: Pagination sizes (where pagination is needed at all) should be large
  and err on the side of fewer clicking than minimizing page sizes and making it awkward.
* Isolate failures to the smallest independent entry, request, root, or transfer,
  within reason.
  Good example: When a transfer fails, other transfers are not failed automatically.
  Bad example: Obsessively endowing every single feature with a separate lifecycle
  and developing a million variations of "degraded" daemon states.
* Preserve exact Soulseek identities and wire spelling unless verified protocol
  semantics require otherwise.
* Prefer one clear owner, model, and contract. Centralize and simplify behavior;
  avoid parallel abstractions, speculative configuration, unnecessary compatibility
  layers, and independent persistence lifecycles unless consistency or failure
  isolation genuinely requires them. Moreover, if it turns out that a feature or
  bugfix could be implemented more cleanly with a preliminary refactor, that refactor
  is encouraged (even if large), before rushing to implement the feature or fix the bug.
* Organize by feature and give human readable and natural names. Avoid file sprawl.
* WebUI themes only supply paint in `webui/src/themes.css`. Use the shared visual
  primitives in `webui/src/ui.css` (buttons, fields, panels, popovers, choices,
  badges and progress) and keep feature styles about layout and domain states.
  Keep markup, behavior and responsive layout common to all themes. New features
  using existing primitives should avoid theme-specific selectors or code.
* Phone layout is one breakpoint (`max-width: 640px`), written as CSS beside each
  feature's desktop rules. Layouts that depend on their own width rather than the
  screen's (the two-line file rows) use a container query. Reuse the shared phone
  patterns (bottom tab bar, slim search field on search pages only, two-line file
  rows, full-screen sheets, title-and-actions headings) instead of phone-specific components or
  per-variant phone grids.
* For high-volume persistence, assess SQL round trips and write amplification as
  well as latency. Prefer set-based operations or prepared, batched writes when
  they preserve ordering, replay and per-entry failure behavior.
* Make daemon-owned work observable. At the operation owner, log coarse lifecycle
  and health transitions with a stable correlation ID, outcome, duration, and safe
  bounded counts; log terminal failures with the full exception once. Use
  `Information` for operator-relevant lifecycle, `Debug` for routine decisions and
  rejections, rate-limited `Warning` for recoverable degradation, and `Error` for
  failed operations. Keep detailed timing breakdowns at `Debug`; `Information`
  may include total duration. Use inline structured `ILogger` calls for occasional
  feature-local diagnostics. Prefer typed `[LoggerMessage]` events for hot paths,
  shared events, or events consumed by ID. Local and remote clients present job
  activity through the existing activity stream. Process diagnostics belong in
  the process that performs the work.
* Logs are for a daemon's operator; the one-shot CLI console is a frontend and
  shows loggers only from `Warning` up. Ask "would a remote CLI user need to see
  this?" If yes, it is job activity (a job or workflow message), a job's state,
  or a session change, which local and remote runs receive alike; never an
  `Information` log. Job notes are visible by default; use `Debug` for the ones
  only `-v` should show.
* Tests are a maintenance liability as well as an asset. Do not add tests automatically
  for every change. Prefer extending existing tests over new files. Test observable
  behavior and failure isolation rather than implementation details
  or any prose/wording. Use stable IDs for UI actions rather than coupling
  behavioral tests to button text. Avoid polling and fixed waits, optimize setup, mark stress
  tests as `Load`, and remove low-value or obsolete tests while preserving meaningful
  behavioral coverage. Tests should suppress application logging unless they assert it.
  Keep the test suite execution time in check, do not let it bloat. Budget each
  CI job below 3 minutes on a 4-core machine including setup/builds: TypeScript tests
  below 30 seconds, C# tests below 90 seconds with the `Load` tests, browser journeys
  below 2 minutes. Everything runs on every PR; there is no nightly run.
* Do not add scattered legacy support junk code. DB migrations are good, but for any
  internal logic, just change it cleanly. Our own clients and the daemon must run the
  same version: raise `LiveProtocol.Version` whenever an older client could no longer
  read a response, including a new enum value.
  Normalize old database representations once in a migration. While persistence is
  not yet deployed, database-breaking changes are also acceptable.
* Tell users what happened to an option you rename or remove. It stops working, without a
  compatibility layer, but add every name it had to `Sockseek.Cli/Services/RemovedOptions.cs`:
  what replaced it, or why it is gone and what to do. The NixOS module shows the same text.
  The changelog entry for a removed feature also says why.
* Only add to stable API endpoints within a major version, as
  `docs/pages/reference/api.md` promises to other programs. CI compares
  `docs/openapi.json` with the last release, but it cannot see behavior: do not change
  what an existing field, value or default means either. An endpoint is experimental
  unless `Sockseek.Server/ApiDocument.cs` lists it as stable; list one only once other
  programs need it and it is ready to be kept. The fields of a stable endpoint are stable
  too, so list there the ones only our own clients need. Experimental parts can become
  stable later, but not the reverse. They and live updates may break in any release.

