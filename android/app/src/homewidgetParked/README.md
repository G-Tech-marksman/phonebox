# Parked home-widget sources (historical)

Active sources live in `src/homewidget/` and compile only into the **widgets**
product flavor (`assembleWidgetsRelease` → `PhoneBoxWidgets.apk`).

- **lean** (default): no AppWidgets — g19-shaped APK; canonical download stays
  `apk-manual-pair-3124/PhoneBox.apk`.
- **widgets**: registers AppWidgets. Fork signing key (`8976…`), not g19/TRY1
  (`f947…`, private key unrecoverable). Uninstall g19 once before sideloading.

Do not move these into `src/main` for the lean/default APK — that reintroduces
`provides-component:app-widget` and breaks the locked g19 update path.
