# Parked home-widget sources

Not on the `main` source set. gtech.30/31 registered these AppWidgets and the published APK
advertised `provides-component:app-widget`, unlike known-good gtech.19/29. Re-enable by moving
back under `src/main` and restoring the manifest receiver/activity after a clean sideload works.
