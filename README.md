# GhTray

GhTray is a small app for Windows and for GNOME on Linux. It shows the GitHub work of your team and the CI status of your repository.

On Windows, GhTray shows its data in two locations on the taskbar:

- **The pill.** The pill is a small panel to the left of the notification area. It shows the faces of the people with active work, the number of active items, and a CI dot.
- **The tray icon.** The tray icon is a round badge in the notification area. It shows the number of active items. The color of its ring shows the CI status.

Click the pill or the tray icon to open the **flyout**. The flyout shows each person, their issue or pull request (PR), the checks, and the CI runs.

---

## Getting started on Windows

Do these steps one time on a new computer. For Linux, see [Getting started on Linux (GNOME)](#getting-started-on-linux-gnome).

### Step 1: Make sure that you have the necessary items

You must have:

- Windows 10 or Windows 11.
- A GitHub account.
- Access to the repositories or the project board that you want to see.

### Step 2: Install the tools

GhTray uses the GitHub CLI to get access to GitHub. You also need the .NET SDK to build GhTray.

1. Open PowerShell.
2. Install the GitHub CLI:

   ```powershell
   winget install --id GitHub.cli
   ```

3. Install the .NET 8 SDK:

   ```powershell
   winget install --id Microsoft.DotNet.SDK.8
   ```

4. Close PowerShell and open it again. This makes the new commands available.

### Step 3: Sign in to GitHub

1. Sign in with the GitHub CLI:

   ```powershell
   gh auth login -s read:project,read:org
   ```

2. Follow the instructions on the screen. Select **GitHub.com** and **Login with a web browser**.
3. If your organization uses single sign-on (SSO), the browser asks you to authorize it. Authorize it.

> **Note:** The `read:project` scope gives access to project boards. The `read:org` scope gives access to boards of an organization. The `repo` scope is included by default.

If you have more than one GitHub account (for example, school and personal), do step 3 one time for each account.

### Step 4: Get the code and build the app

1. Clone the repository:

   ```powershell
   git clone https://github.com/RuneHerreman/github-system-tray.git
   cd github-system-tray
   ```

2. Build the app:

   ```powershell
   dotnet publish src/GhTray.Windows/GhTray.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
   ```

The build makes one file: `publish\GhTray.exe`. The file is approximately 68 MB. It does not need an installed .NET runtime.

### Step 5: Start the app

1. Start the app:

   ```powershell
   .\publish\GhTray.exe
   ```

2. The **GhTray settings** window opens automatically on the first start.

### Step 6: Select what to show

The settings use **views**. A view is a set of one account, one optional project board, and one or more repositories.

1. In **Account**, select your GitHub account.
2. In **Board**, select a project board. If you do not use a board, select **(no board)**.
3. In **Active columns**, select the board columns that show active work. For example, select "In progress" and "In review".
4. In **Repositories**, select one or more repositories. The first repository that you select shows the CI/CD data.
5. In **Name**, type a name for the view.
6. Click **Save**.

The pill and the tray icon show data after some seconds.

### Step 7: Make the tray icon always visible

Windows 11 puts new tray icons in the overflow menu (the **^** arrow).

1. Click the **^** arrow on the taskbar.
2. Drag the GhTray icon to the taskbar.

You can also go to **Settings › Personalization › Taskbar › Other system tray icons**. Set **GhTray** to **On**.

### Step 8: Start GhTray with Windows (optional)

1. Right-click the tray icon.
2. Click **Start with Windows**.

---

## Getting started on Linux (GNOME)

On Linux, GhTray is a GNOME Shell extension. It shows the faces, the count and the CI dot in the top bar. Click it to open the menu with the same data as the Windows flyout.

The extension uses a helper program, `ghtray`, to get the data from GitHub. The install script builds the helper and installs both.

### Step 1: Make sure that you have the necessary items

You must have:

- GNOME Shell 45 or newer (for example, Ubuntu 24.04 or Fedora 39). To see the version, run `gnome-shell --version`.
- A GitHub account with access to the repositories or the project board.

### Step 2: Install the tools

1. Install the GitHub CLI. Use the instructions for your distribution on [cli.github.com](https://cli.github.com).
2. Install the .NET 8 SDK. For example, on Ubuntu:

   ```bash
   sudo apt install dotnet-sdk-8.0
   ```

   On Fedora:

   ```bash
   sudo dnf install dotnet-sdk-8.0
   ```

3. Make sure that `git` is installed.

### Step 3: Sign in to GitHub

1. Sign in with the GitHub CLI:

   ```bash
   gh auth login -s read:project,read:org
   ```

2. Follow the instructions on the screen. If your organization uses SSO, authorize it in the browser.
3. If you have more than one GitHub account, do step 3 one time for each account.

### Step 4: Get the code and install the extension

1. Clone the repository:

   ```bash
   git clone https://github.com/RuneHerreman/github-system-tray.git
   cd github-system-tray
   ```

2. Run the install script:

   ```bash
   ./scripts/install-gnome.sh
   ```

The script builds the helper and copies the extension to `~/.local/share/gnome-shell/extensions/ghtray@runeherreman.github.io`.

### Step 5: Enable the extension

1. Log out and log in again. GNOME Shell loads new extensions only when you log in.
2. Enable the extension:

   ```bash
   gnome-extensions enable ghtray@runeherreman.github.io
   ```

You can also enable it in the **Extensions** app.

### Step 6: Select what to show

1. Open the **Extensions** app.
2. Click the settings button of **GhTray**.
3. Click **+** to add a view.
4. Select the **Account**, the **Board**, the **Active columns**, and the **Repositories**.
5. Click **Save**.

The top bar shows the data after some seconds. Click it to open the menu. Use **View** in the menu to change between views.

### Update the extension

1. Get the new code:

   ```bash
   git pull
   ```

2. Run the install script again:

   ```bash
   ./scripts/install-gnome.sh
   ```

3. Log out and log in again.

### Differences from Windows

- The data shows in the top bar, not in the system tray. GNOME has no system tray by default.
- The configuration file is `~/.config/ghtray/config.json`.
- Notifications use the GNOME notification list. Click a notification to dismiss it. It does not open the link.
- The repo folder function (**Choose repo folder…**) is not available. Add the repository to the view in the settings.
---

## Use the app

### The pill

- Each face shows one person. The small dot on the face shows the status of the person:

  | Dot color | Status |
  |---|---|
  | Green | In progress |
  | Purple | In review |
  | Red | Blocked |
  | Grey | No active item |

- The number shows the quantity of active items (issues and PRs in an active column).
- The dot on the right shows the CI status of the default branch:

  | Dot color | CI status |
  |---|---|
  | Green | The checks passed. |
  | Red | The checks failed. |
  | Amber | The checks are running. |
  | Grey | There are no checks. |

- Hold the pointer on the pill to see a description.
- Click the pill to open the flyout.

### The flyout

- **Faces:** Hold the pointer on a face to see the work of that person. Click a face to open the main item of that person.
- **Card:** The card shows the issue title, the repository and the issue number, the PR checks, and other items of the person.
- **Waiting for your review:** This list shows the PRs that ask for your review.
- **CI/CD:** This section shows the status of the default branch, your current branch, the last workflow runs, and the last deployment.
- **Pin icon:** Click the pin to keep the flyout open. Then you can click other windows or make a screenshot.
- **Refresh icon:** Click it to get new data immediately.
- Push **Esc** or click outside the flyout to close it.

### The menu

Right-click the tray icon to open the menu:

| Menu item | Function |
|---|---|
| Refresh now | Gets new data immediately. |
| Open project in browser | Opens the board (or the repository) on GitHub. |
| View › | Changes to a different view. |
| Settings… | Opens the settings window. |
| Choose repo folder… | Adds a local clone to the active view. GhTray also shows the CI of your current branch. |
| Forget repo folder | Removes the local clone from the view. |
| Show on taskbar | Shows or hides the pill. |
| Start with Windows | Starts GhTray when you sign in to Windows. |
| Exit | Stops GhTray. |

### Notifications

GhTray shows a Windows notification when:

- The checks on the default branch fail.
- A person asks for your review.

Click the notification to open the run or the PR. You can disable the notifications in the settings window.

---

## How GhTray gets the data

### Statuses

| Source | Status rules |
|---|---|
| Project board | The column of the item gives the status. A column name with "review" gives "In review". A column name with "block" gives "Blocked". |
| Pull request | A draft PR is "In progress". An open PR is "In review". The PR shows under its assignees. If it has no assignees, it shows under its author. |
| Issue | An assigned issue is "In progress". If the issue has a linked open PR, it is "In review". |
| Label | An item with the label `blocked` is "Blocked". |
| Commits | A person who committed to the default branch in the last 14 days shows with a grey dot. |

If an item is on the board and in a repository, GhTray shows it one time. The status from the board has priority.

### Updates

GhTray does a quick check for changes every 15 seconds:

- For each repository, it asks GitHub if the issues, PRs, workflow runs, or commits changed. If there is no change, GitHub sends "304 Not Modified". These answers do not count against your rate limit.
- For the board, it reads the time of the last change.

When GhTray finds a change, it gets all the data again. Usually, changes show in 15 to 30 seconds. GhTray also gets all the data every `pollMinutes` minutes.

---

## Multiple accounts

You can use more than one GitHub account. For example, use one account for school and one account for personal work.

1. Sign in to each account with the GitHub CLI (see step 3).
2. Make one view for each account in the settings window.
3. Use **View ›** in the menu to change between the views.

GhTray does not change the active account of the GitHub CLI.

---

## Configuration file

The settings window saves the data in `config.json`. On Windows, this file is in the same folder as `GhTray.exe`. On Linux, it is `~/.config/ghtray/config.json`. You can also change the file with a text editor.

> **Caution:** The settings window removes the comments from `config.json` when you save.

Example:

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

| Key | Function | Default |
|---|---|---|
| `account` | The GitHub CLI account for the view. | The active account |
| `project.activeStatuses` | The board columns that show active work. | In Progress, In Review, Blocked |
| `repos.names` | The repositories. The first one shows the CI/CD data. | (none) |
| `repos.commitDays` | People who committed in this number of days show with a grey dot. | 14 |
| `repos.blockedLabels` | Labels that give the status "Blocked". | blocked |
| `ci.deployEnvironment` | The GitHub environment for the deployment line. Use `""` to hide the line. | production |
| `pollMinutes` | The time between two full updates. | 3 |

GhTray keeps the active view, the repo folder, and the pill setting in `%LOCALAPPDATA%\GhTray\state.json`.

You can also use the `GITHUB_TOKEN` environment variable, `GH_TOKEN`, or the `"token"` key instead of the GitHub CLI.

---

## Troubleshooting

| Problem | Solution |
|---|---|
| The flyout shows "Token is missing the read:project scope". | Make the account the active GitHub CLI account. Then run `gh auth refresh -s read:project`. |
| The settings window shows no boards for an organization. | Authorize SSO for the organization. Run `gh auth refresh -s read:project,read:org`, then authorize in the browser. |
| The settings window shows "No accounts in the GitHub CLI". | Run `gh auth login -s read:project,read:org`. Then click **Reload**. |
| The flyout shows "Repository … not found". | Make sure that the account of the view has access to the repository. |
| The tray icon is not visible. | Look in the overflow menu (the **^** arrow). Do step 7. |
| The pill is not visible. | Right-click the tray icon. Make sure that **Show on taskbar** has a check mark. The pill hides when the taskbar is vertical, when it hides automatically, or when a full-screen app runs. |
| The app stops unexpectedly. | Look in `%TEMP%\GhTray.log` for the error. |

---

## About the pill

Windows gives each tray icon only one small square. Windows 11 does not support taskbar toolbars. Because of this, the pill is a separate small window on the taskbar. The taskbar is the owner of the pill, so the pill stays on top of the taskbar.

The pill is not an official part of the taskbar. A large Windows update can move or hide it. The tray icon continues to work. You can hide the pill with **Show on taskbar** in the menu.

---

## Project layout

| Folder | Content |
|---|---|
| `src/GhTray.Core` | The GitHub queries, the views, the change checks, and the notification rules. Windows and Linux use this code. |
| `src/GhTray.Windows` | The Windows app: tray icon, pill, flyout, and settings window. |
| `src/GhTray.Cli` | The `ghtray` helper for the GNOME extension. |
| `gnome/` | The GNOME Shell extension and its preferences window. |
| `scripts/` | The install script for GNOME. |

---

## Limits

- For each repository, GhTray reads a maximum of 50 open PRs, 50 assigned issues, 100 commits, and 6 workflow runs.
- The flyout shows a maximum of 21 faces. The pill shows a maximum of 4 faces. People with active work show first.
- GitHub does not record when an item moved to a column. Because of this, GhTray cannot show how long a person works on an item. The card shows the time of the last change.
- If one repository or board fails, GhTray shows a warning. The data from the other sources stays visible.
