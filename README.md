# GhTray

A small Windows tray app that shows **who's working on what** on GitHub, and whether CI is green.

- **Taskbar pill:** stacked faces of the people with active work, the number of active items, and a CI dot. It docks just left of the notification area.
- **Tray icon:** the same count in a circle. Its ring is the CI state of the default branch (green, red, or amber while running).
- **Flyout:** opens when you click either one.
  - **Faces:** one per contributor, with a status dot: in progress, in review, blocked, or nothing active.
  - **Hover card:** hover a face to see that person's issue, branch, linked PR and its checks, plus any other items. Click a face to open their main item.
  - **Review requests:** PRs waiting for your review.
  - **CI/CD:** the default branch's state, your current branch's latest run, recent workflow runs, and the last production deploy ("3 commits behind").
- **Toasts:** when the default branch goes red, and when someone requests your review. Click the toast to open the run or the PR.

## Where the data comes from

| Source | Who shows up, and with which status |
|---|---|
| **Repo folder** (right-click › *Choose repo folder…*) | A local clone. The app reads its `origin` remote and the checked-out branch, and refreshes when you switch branches. This repo also gets the CI/CD section. |
| **`repos`** in `config.json` | Open PRs go under their assignees, or the author if there are none. A draft PR means *in progress*, otherwise *in review*. Assigned open issues are *in progress*, or *in review* once they have a linked open PR. A `blocked` label means *blocked*. People who committed to the default branch recently show as grey faces. |
| **`project`** in `config.json` | A Projects v2 board. Items in the `activeStatuses` columns are shown. A column name with "review" or "block" sets the dot colour. |

You can mix the sources. Items are merged per person and de-duplicated by URL, and the board's status wins.

## Setup

### 1. Token

The token is looked up in this order: the `GITHUB_TOKEN` environment variable, `GH_TOKEN`, `"token"` in `config.json`, then the GitHub CLI (`gh auth token`) if you're logged in.

Scopes:

- `repo` (private repos, Actions runs)
- `read:project` (boards)
- `read:org` (org boards)

To add the board scope to your `gh` login:

```powershell
gh auth refresh -s read:project
```

### 2. Pick what to watch

The quickest way is right-click › **Choose repo folder…** and select a local clone. No config file is needed for that.

For more repos or a board, use right-click › **Edit config**. It creates `config.json` next to the exe from [config.example.json](config.example.json), and changes apply as soon as you save. Every key is optional and has a default:

```jsonc
{
  "project": { "ownerType": "organization", "owner": "my-org", "number": 1,
               "activeStatuses": ["In Progress", "In Review", "Blocked"], "includeDrafts": true },
  "repos":   { "names": ["my-org/api"], "commitDays": 14, "blockedLabels": ["blocked"] },
  "ci":      { "enabled": true, "deployEnvironment": "production" },
  "notifications": { "mainFailed": true, "reviewRequested": true },
  "pollMinutes": 3
}
```

The app saves the repo folder and the pill on/off setting itself, in `%LOCALAPPDATA%\GhTray\state.json`.

## Menu

Right-click the tray icon:

- Refresh now
- Open in browser
- Choose or forget the repo folder
- Edit config
- **Show on taskbar** (the pill)
- Start with Windows
- Exit

## About the taskbar pill

Windows only gives tray icons a single square, and the old taskbar toolbars (deskbands) are gone in Windows 11. So the pill is a small separate window. The taskbar owns it, which keeps it above the taskbar, and it's placed next to `TrayNotifyWnd`. It hides itself:

- when the taskbar is auto-hidden or vertical
- while a full-screen app or presentation runs

It comes back after Explorer restarts. It isn't an official taskbar slot, though, so a big Windows taskbar update could move or hide it. The tray icon keeps working either way, and you can turn the pill off from the menu.

## Build

You need the .NET 8 SDK or newer.

```powershell
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```

This gives you `publish\GhTray.exe`, a single self-contained exe of about 68 MB with no console window. Unexpected crashes are logged to `%TEMP%\GhTray.log`.

## Limits

- Per repo, it reads the 50 most recently updated open PRs and 50 assigned issues, the last 100 default-branch commits in the `commitDays` window, and the 6 most recent workflow runs.
- The flyout shows up to 21 faces. Active people come first.
- The status badge can't say *how long* someone has been in a column, because GitHub doesn't record when an item moved. The card shows when the item was last updated instead.
- If one configured repository fails, for example because of a typo or no access, the whole refresh reports that error. The last good data stays on screen.
