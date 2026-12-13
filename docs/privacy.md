---
title: Privacy Policy
---

# RED/T Privacy Policy

**Effective date:** December 13, 2026
**Publisher:** LanDen Labs

RED/T (Remove Empty Directories with Trash) is a free Windows desktop utility that finds folders
that are empty, or that hold only "trash" files you choose, and deletes them. This policy explains
what the app reads, what leaves your computer, and what is stored.

## Summary

- RED/T has **no accounts, no ads, no analytics, no telemetry, no tracking and no crash
  reporting**.
- It is **free**. There are no fees, subscriptions or in-app purchases.
- LanDen Labs **does not collect, receive or store any of your data**. There is no RED/T server.
- The app **makes no internet or network connections**. Everything it shows is read on your PC and
  shown only to you.

## Information the app reads on your PC

To find empty folders, RED/T reads, locally, the folders you choose to scan:

- folder and file **names**, **attributes** (hidden, system, read-only) and **sizes**, to decide
  whether a folder is empty or holds only the trash files you listed in **Settings**.

The app **does not open or read the contents of your files**. It only looks at names, attributes
and sizes. What it finds is shown in the app's tree and list views and is **not sent to LanDen
Labs or anyone else**.

## Network activity

RED/T doesn't connect to the internet or your local network, and it doesn't check for updates.

## Actions you choose to take

Some features change your PC or open another program only when you click them:

- **Delete** (All, Branch or Selected) deletes the empty folders shown, together with any trash
  files inside them that match your settings. Deleted items are removed directly and **do not go to
  the Recycle Bin**. Nothing is deleted until you click a delete button.
- **Open** in the list view opens the folder in Windows File Explorer.
- **Show Log** opens the log file in your default text editor.
- **As Admin** restarts RED/T with administrator rights after a Windows (UAC) prompt.
- **Integrate into Windows Explorer** in **Settings** adds a *Remove empty dirs* entry to the
  right-click menu for folders (see below).
- The **landenlabs.com**, **GitHub** and **jonasjohn.de** links in the **About** tab open those
  pages in your web browser.

## Information stored on your PC

RED/T saves your settings in a file named `red.config`, in the same folder as `REDT.exe`: the
folders you last scanned, your scan options (keep system folders, skip hidden folders, ignore 0 KB
files, delete read-only items, maximum depth and folder count), your lists of trash files and
folders to ignore, and the log file location.

RED/T writes a log file, by default `%AppData%\redt.log`, or another location you choose in
**Settings**. It records when each scan started, the folders scanned, the full path of each folder
deleted, and any errors.

If you turn on **Integrate into Windows Explorer**, the app adds a `Folder\shell\Remove empty dirs`
key to the Windows registry (`HKEY_CLASSES_ROOT`), holding the path to `REDT.exe`. Turning the
option off removes the key.

This data never leaves your PC. To delete it, turn off **Integrate into Windows Explorer**, then
delete `red.config` and the log file (or the RED/T folder).

## Children

RED/T is a general-purpose utility. It is not directed at children and collects no personal
information from anyone.

## License

RED/T is open source under the
[Apache License 2.0](https://github.com/landenlabs/cs-redt/blob/master/LICENSE). You can read all
of its source code on [GitHub](https://github.com/landenlabs/cs-redt) and confirm what this policy
describes.

## Changes to this policy

If the app's behavior changes in a way that affects privacy, this page will be updated and the
effective date above will change. The history of this page is public on
[GitHub](https://github.com/landenlabs/cs-redt/commits/master/docs/privacy.md).

## Contact

For questions about this policy, open an issue at
[github.com/landenlabs/cs-redt/issues](https://github.com/landenlabs/cs-redt/issues).
