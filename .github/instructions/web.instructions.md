---
description: Kenny's Blazor UI, localization and Tailwind conventions
applyTo: "src/Kenny.Web/**"
---

- Keep components thin. Show state and call Core services; never run a long job on the Blazor circuit.
- Use [Messages](../../src/Kenny.Web/Messages.cs) and update both [English](../../src/Kenny.Web/Resources/Messages.resx)
  and [German](../../src/Kenny.Web/Resources/Messages.de.resx) catalogs, including page titles,
  accessibility labels and dynamic browser text. Pass localized copy to JavaScript, not inline strings.
  Localize display values, not draft, database or API formats. See [localization](../../docs/design.md#localization).
- Design for the PC first. Stack sections on narrow screens and keep them usable. Keep text contrast
  at least 4.5:1. Artwork is decorative, not the only indication of state.
- Use Tailwind utilities in markup and the [shared theme](../../src/Kenny.Web/Styles/app.css)
  (`btn`, `card`, `input`, `alert`, `badge`). No new scoped `.razor.css`. A class built at runtime
  such as `status-@state` needs an explicit rule in the source stylesheet; Tailwind cannot discover it.
  Do not edit generated `wwwroot/app.css`. Use the [watcher](../../docs/development.md#build-test-run) during hot reload.
- Follow [Kenny's visual identity](../../docs/design.md#look-and-feel). Kenny the dog is a boy (he/him);
  “Good boy!” fits a success, not an error or confirmation.
