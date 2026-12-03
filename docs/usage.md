# Using Branchline

[Back to the README](../README.md)

## Review and commit

Open **Commit** with `⌘0` and select a file to see its diff. Check the files you want under **Changes** or **Unversioned Files**. If you prefer to stage and unstage changes explicitly, switch to **Git Index** from the Commit panel's menu.

**Fetch** checks the remote for new commits. **Update Project** applies commits you've already fetched to the current branch. **Push** previews the destination and outgoing commits before you send them.

If Git stops on a conflict, edit the affected files, stage the fixes in **Git Index**, and click **Continue**. **Abort…** asks for confirmation before ending the operation.

## Browse history

Select a branch in Git Log to browse its history. Use the branch menu for checkout, comparison, merge, or rebase. Git Log can search commit messages and hashes, filter by author, or show a file's history across renames. Right-click a commit to find **Cherry-Pick**, **Revert Commit**, or **Reset Current Branch to Here…** when available.

Drag the divider in a side-by-side diff to resize either column. Double-click to return to an even split. To turn syntax highlighting off, choose **View → Diff Syntax Highlighting**.

## Work across projects

- Add repositories with `⌘O` or drag their folders into the window. Drag the tabs to reorder them.
- Open a file in **Project** to edit it. Text files up to 512 KiB save after a pause in typing. Press `⌘S` to save immediately.
- Right-click a file in **Commit** to edit it or move it to the Trash. With the file list focused, `⌘Z` restores the last file moved to the Trash in Branchline.
- Run a script from the root `package.json` with the Play button. The terminal shows its output and exit status.
- The terminal starts in the repository root. Use **+** to add a session. Sessions stay open when you hide the panel or switch projects.

## Keyboard shortcuts

| Keys | Action |
| --- | --- |
| `⌘0` | Toggle Commit |
| `⌘1` | Toggle Project |
| `⌘9` | Toggle Git Log |
| `⌥F12` | Toggle Terminal |
| `⌘K` | Focus the commit message |
| `⌥⌘K` | Commit and Push |
| `⇧⌘K` | Push |
| `⌘T` | Update Project |
| `⌘D` | Show Diff |
| `F7`, `⇧F7` | Next or previous change |
| `⌃⇧→`, `⌃⇧←` | Next or previous file |
| `⌥⌘A` | Toggle inclusion or stage the selected file |
| `⌥⌘Z` | Roll back unstaged changes with confirmation |
| `⌃⌥M` | Toggle Amend |
| `⌃V`, `⇧⌘A` | VCS Operations and Find Action |
| `⌘F` | Search Git Log |
| `⌘O`, `⌘W` | Open repositories or close the current tab |
| `⇧⌘[`, `⇧⌘]` | Switch project tabs |

For the full list, open **Git → Keyboard Shortcuts**. Depending on your keyboard settings, function keys may require holding `fn`.

## Update Branchline

Quit Branchline, open the new DMG, and replace the copy in Applications. Your repositories, settings, and commit drafts are stored separately.
