# Copilot Instructions

## Azure Guidelines
- @azure Rule - Use Azure Tools - When handling requests related to Azure, always use your tools.
- @azure Rule - Use Azure Best Practices - When handling requests related to Azure, always invoke your `azmcp_bestpractices_get` tool first.
- @azure Rule - Enable Best Practices - If you do not have an `azmcp_bestpractices_get` tool ask the user to enable it.

## Update Settings
- Prefer app-specific update settings to be grouped in a clean, collapsible section that stays hidden when Auto-update is disabled.
- Use executable AssemblyVersion for update comparisons and display; do not substitute ProductVersion or FileVersion.
- Log managed-app updater history, including checks and statuses, and record when an update was performed. Do not treat installer success/exit code itself as proof of completion. Log a failure only when the installer returns the configured explicit failure code.

## Configuration Guidelines
- Ensure the ICACLS account remains an adjustable field in the GUI and in the unified JSON configuration.
- The taskbar admin configuration button should invoke the existing Ctrl+Shift+Alt+C configuration shortcut rather than launching a new ShellLauncher instance.

## Logging Guidelines
- When interpreting log timestamps, distinguish hours, minutes, seconds, and UTC offsets, and confirm ambiguous shorthand before inferring intervals.
