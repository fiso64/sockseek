# Web UI guidance

The general rules are in `../AGENTS.md`. Paths here are relative to `webui/`.

* Themes only supply paint in `src/themes.css`. Use the shared visual primitives in
  `src/ui.css` (buttons, fields, panels, popovers, choices, badges and progress) and keep
  feature styles about layout and domain states. Keep markup, behavior and responsive layout
  common to all themes. New features using existing primitives should avoid theme-specific
  selectors or code.
* Text must stay readable in every theme, light and dark. `e2e/themes.spec.ts` checks the
  colors in `src/themes.css`: text on every surface, and the difference between page, cards,
  borders and the two greys. Fix a color that fails, not the limit. Do not dim text with
  `opacity`, which the test cannot see; use `--muted` or `--faint`. Disabled or refreshing
  content may be dimmed.
* A feature's CSS sits beside its components (`src/domains/chat/chat.css`) and is imported
  in `src/main.ts`, where later files win. Do not rely on that order between two features.
* Primitives own their size as well as their paint: a feature places a button, field or
  badge and sets its width, never its height, padding or text size. Controls are `small`
  (28px: rows, toolbars, panel headers, inside other controls), the default (36px) or
  `large` (44px: search bar, message box, floating selection bar), and controls side by side
  share a height. A button that is only an icon is `icon-button`.
* A page starts with a `.page-heading`, or a `.detail-heading` for one search or job. Every
  dialog, popover or side panel with a title starts with `PanelHeader`. Give them a title,
  tools and tabs or a filter, never their own layout. Below those there are two titles:
  `section-title` over a group of rows, cards or settings, and `card-title` inside a card.
* Space with 2, 4, 6, 8, 12, 16, 20 or 24px: 8px between things that belong together, 12px
  between groups, 16px inside panels. Other values are for alignment, such as indenting text
  past a checkbox.
* Phone layout is one breakpoint (`max-width: 640px`), written as CSS beside each feature's
  desktop rules. Layouts that depend on their own width rather than the screen's (the
  two-line file rows) use a container query. Reuse the shared phone patterns (bottom tab
  bar, slim search field on search pages only, two-line file rows, full-screen sheets,
  title-and-actions headings) instead of phone-specific components or per-variant phone
  grids.
* Be careful when changing search results and transfer lists: they can hold thousands of rows,
  and it is easy to make them slow without noticing on a small list. Off-screen items are
  skipped (`skip-offscreen`) and long lists are built in steps; keep both working. Avoid
  measuring layout per row, selectors that make the browser recheck the whole list, and
  changes that rebuild every row when one changes. Compare speed before and after on a long
  list if the effect is not obvious.
