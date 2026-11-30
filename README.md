# GhTray

A small Windows tray app that shows **who's working on what** on GitHub. Click the icon in the notification area and a popup opens above the taskbar, grouped by person.

It can read from two sources. You can use either one, or both (items are then merged per person and de-duplicated by URL):

| Source | What counts as "working on" |
|---|---|
| **`project`**: a Projects v2 board | Items whose single-select `Status` field is one of `activeStatuses` (default `In Progress`). Issues, PRs and, optionally, draft issues. |
| **`repos`**: one or more repositories | Open PRs (under their assignees, or the author if there are none), open issues that have an assignee, and optionally "N commits in the last X days" per author on the default branch. |

The badge counts distinct active items. Commit summaries are listed but not counted.

## Setup

### 1. Token

The token is looked up in this order:

1. `GITHUB_TOKEN` environment variable
2. `GH_TOKEN` environment variable
3. `"token"` in `config.json`
4. the GitHub CLI (`gh auth token`), if you're logged in

Scopes for a classic PAT:

- `repo` for private repositories
- `read:project` for the `project` source
- `read:org` for organization-owned projects

If you use the `gh` CLI token, add the project scope once:

```powershell
gh auth refresh -s read:project
```

### 2. Config

Right-click the icon and choose **Edit config**. This creates `config.json` next to the exe from the example and opens it in Notepad. Changes apply as soon as you save.

```jsonc
{
  "project": {
    "ownerType": "organization",   // or "user"
    "owner": "my-org",
    "number": 1,                   // github.com/orgs/my-org/projects/1
    "statusField": "Status",
    "activeStatuses": ["In Progress"],
    "includeDrafts": true
  },
  "repos": {
    "names": ["my-org/api", "my-org/web"],
    "includePullRequests": true,
    "includeAssignedIssues": true,
    "commitDays": 0                // e.g. 7 to add a commit summary per author
  },
  "pollMinutes": 5,
  "token": ""
}
```

Delete a section if you don't want that source.

## Using it

- **Left-click**: show or hide the popup. It also closes on Esc or when you click elsewhere. Each row opens its issue or PR in the browser. Draft issues open the board.
- **Right-click**: Refresh now · Open project in browser · Edit config · Start with Windows · Exit.
- **Icon**: green with the count when something is active, grey at 0. A red ring means the last refresh failed. The previous data stays visible, and the error shows in the tooltip and the popup header.
- The popup follows the Windows light/dark app theme.
- Only one copy runs at a time. Unexpected crashes are logged to `%TEMP%\GhTray.log`.

## Build

You need the .NET 8 SDK or newer.

```powershell
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```

This gives you `publish\GhTray.exe`, a single self-contained exe of about 68 MB (WinForms can't be trimmed). It needs no installed .NET runtime and opens no console window. Put `config.json` next to it.

## Limits

- `repos` reads at most the 100 most recently updated open PRs and 100 assigned open issues per repository, and the last 100 commits in the commit window.
- If one configured repository fails, for example because of a typo or no access, the whole refresh reports that error.
