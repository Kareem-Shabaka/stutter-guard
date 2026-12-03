# Security policy

## Supported versions

| Version | Supported |
| :--- | :--- |
| 1.4.x | Yes |
| < 1.4 | No |

## Reporting a vulnerability

Report privately through GitHub Security Advisories:
<https://github.com/Kareem-Shabaka/stutter-guard/security/advisories/new>

Please do not open a public issue for a vulnerability. Include what you did, what happened, and what you
expected; a proof of concept is welcome. You can expect an acknowledgement within 7 days. If the report is
valid, the fix ships in the next release and the advisory credits you, unless you ask to stay anonymous.

## Security model

Stutter Guard is a local, single-process Windows desktop application. It runs elevated: the executable
requests `requireAdministrator`, because machine-scope configuration - registry writes under `HKLM`, device
properties, power plans and, when selected, scheduled tasks - requires it.

It holds no accounts and no secrets of its own. There is no sign-in, no licence server, and no user
database.

Its own state lives in `%ProgramData%\Stutter Guard\`: `journal.json` (the originals recorded before any
write), `Backups\`, and the generated `undo-all.ps1`. That directory is security-relevant because Revert and
Safe Mode recovery both depend on it.

### In scope

- **Privilege escalation.** An unprivileged user who can redirect or influence a registry, PnP device, power
  or scheduled-task write made by the elevated process, or who can tamper with `%ProgramData%\Stutter Guard\`
  so that recovery restores attacker-chosen values.
- **Untrusted input parsing.** Malformed PnP device names, driver version strings, or registry values that
  cause anything beyond a clean parse failure.
- **Build and release supply chain.** Workflows, dependencies, or artefacts in this repository that could let
  someone else's code into a published build, or tamper with a released asset.

### Network surface

The application makes no connection on launch, on a timer, or in the background. Outbound requests happen
only when a user presses a button, and each one shows the exact payload before it is sent.

| Action | Destination | Data |
| :--- | :--- | :--- |
| **Submit hardware report** | An address configured on this machine, or one injected into an official release build | The hardware report shown in the preview, verbatim |
| **Send feedback** | The same address | The text and attachments shown in the preview |
| **Download test file** (interrupt check, only if ticked) | `speed.cloudflare.com` | None sent; the response is discarded unread |

The public source repository contains no reporting endpoint. Official release builds inject one at build
time from repository secrets, so it is present in the shipped binary but not in the source tree. When no
address is available, the app asks for one or saves the report to a file instead.

## Out of scope

- Configuration changes the application applies correctly after the user confirms them. Every write is
  recorded in the journal before it happens and is reversible through Revert or `undo-all.ps1`.
- Scenarios where an attacker already has administrator privileges on the host (this application runs elevated by design).

## Recovery

If a change leaves Windows unusable, boot into Safe Mode and run:

```text
%ProgramData%\Stutter Guard\undo-all.ps1
```

It restores the recorded originals and needs neither the application nor this repository.
