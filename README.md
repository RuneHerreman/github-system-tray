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
- **Pin** (header icon): keeps the flyout open while you click elsewhere, for example to take a screenshot.

## How it stays up to date

Every 15 seconds GhTray does a cheap change check rather than a full reload:

- **Each repo:** conditional requests (ETags) on recently updated issues and PRs, workflow runs, and default-branch commits. When nothing changed, GitHub answers "304 Not Modified", and those answers don't count against your rate limit.
- **The board:** its `updatedAt` stamp, which moves whenever any item changes (1 GraphQL point).

Only when something changed does it do a full refresh, so updates usually show within 15–30 seconds. A full refresh also runs every `pollMinutes` as a fallback. GitHub webhooks would be instant, but they need a public server, which a desktop app doesn't have.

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

**More than one account**, for example school and personal: log both into the GitHub CLI with `gh auth login`. Each view (see below) picks which login it uses. GhTray asks `gh auth token --user <login>` and never switches your active `gh` account.

### 2. Pick what to watch: Settings

Right-click › **Settings…**. It also opens by itself on first run. Settings work with **views**. A view is:

- **Account:** one of your GitHub CLI logins.
- **Board:** optional. Pick from every board that account can see, then tick which **columns** count as active. The columns are read from the board itself.
- **Repositories:** pick from the account's repos (filterable), or type any `owner/name`. The first repo you check gets the CI/CD section.
- **Deploy environment:** the GitHub environment used for the "N commits behind" line.

Make one view per context, for example "School project" and "Personal". Switch between them with right-click › **View**. Only the active view's sources are fetched, so people from one view never show up in another.

Settings saves to `config.json` next to the exe, and the app reloads it right away. You can still edit the file by hand. Note that saving from the window drops comments, and every key has a default:

```jsonc
{
  "views": [
    {
      "name": "School project",
      "account": "school-login",
      "project": { "ownerType": "organization", "owner": "my-org", "number": 41, "activeStatuses": ["In progress", "In review"] },
      "repos":   { "names": ["my-org/api"], "commitDays": 14, "blockedLabels": ["blocked"] },
      "ci":      { "deployEnvironment": "production" }
    }
  ],
  "notifications": { "mainFailed": true, "reviewRequested": true },
  "pollMinutes": 3
}
```

An older config without `views` (a top-level `project`/`repos`, plus an optional `accounts` owner → login map) still works. Settings turns it into one view the first time you save.

Each source is fetched on its own, so if one repo or board fails, it shows as a warning over the data that did load.

The quickest way to watch a single repo is right-click › **Choose repo folder…** and pick a local clone. That repo is added to the active view and follows your checked-out branch.

The app keeps the active view, the repo folder and the pill on/off setting in `%LOCALAPPDATA%\GhTray\state.json`.

## Menu

Right-click the tray icon:

- Refresh now
- Open in browser
- **View ›** switch between your views
- **Settings…**
- Choose or forget the repo folder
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
