# PackIt

A free, open-source Windows program for creating and extracting archives. It is built from open-source
components that are free to use, also commercially. `THIRD-PARTY-NOTICES.md` lists them.

| | Formats |
|---|---|
| Create and modify | ZIP and PACKIT (optional AES-256 or ZipCrypto password) |
| Create | 7z (optional AES-256 password, which also hides the file names) and TAR.GZ |
| Open and extract | ZIP, PACKIT, 7z, RAR, TAR, TAR.GZ, TAR.BZ2, TAR.XZ, GZ |

## Install

Run `PackIt-Setup.exe`. It installs PackIt for your own Windows account and needs no administrator rights.

- **Update:** PackIt tells you when there is a new version. Close PackIt and run the newer setup file. Your options stay as they are.
- **Uninstall:** in Windows, go to **Settings > Apps > Installed apps**. This also removes PackIt from File Explorer. Your
  archives stay.

The setup file has no digital signature. If it was downloaded, Windows may warn about it; choose **More info > Run anyway**.
Some company PCs do not allow unsigned programs at all.

You can also use `PackIt.exe` by itself without installing it.

## Use

Drop files on the window to compress them, or an archive to open it.

New archives are `.packit` files, unless you choose another type under **File type**. A `.packit` file is a normal zip with another
name: someone without PackIt can rename it to `.zip` and open it with any zip program.

| File type | Method | Choose it for |
|---|---|---|
| `.packit`, `.zip` | Deflate | Archives that open everywhere |
| `.packit`, `.zip` | Zstandard | Smaller archives that are still made fast. Windows Explorer and older programs cannot open them |
| `.7z` | LZMA2 | The smallest archives. They take longer to make, and need 7-Zip, PackIt or a similar program |
| `.tar.gz` | Deflate | Linux and Mac |

PackIt compresses on all processor cores but one, so that the PC stays usable. With 7z, more cores only help when there is more
than one block of data: 4 MB with Fast, 16 MB with Normal and 64 MB with Maximum. Each of those cores needs about 13 times as
much memory as the block; PackIt uses fewer cores if that would take more than a quarter of the PC's memory.

To open other archives by double-clicking them, right-click one in File Explorer, choose **Open with > Choose another app**,
and pick `PackIt.exe`.

**Options**, at the top right, opens a window with these settings. They apply only to your own Windows account. Everything starts
switched off, except that dark mode starts as System value, and that PackIt tells you about new versions.

- **Show PackIt in the right-click menu** adds a PackIt submenu to File Explorer. It opens, extracts and tests archives, and
  adds files and folders to a `.packit` or `.zip` file. On a single shortcut, it works with the file or folder that the
  shortcut points to.
- **Show "Un-PackIt" when dragging with the right mouse button** adds an entry to the menu that appears when you let go. It
  extracts the archives you dragged straight into that folder, and asks first if a file already exists.
- **Show PackIt in the "Send to" menu** opens the archive you send to PackIt, and compresses anything else.
- **Open .packit files with PackIt** lets you double-click them, and gives them PackIt's icon.
- **Tell me when there is a new version** shows a link at the bottom of the window. **Check now** looks right away.
- **Dark mode** is On, Off or System value, which follows the dark mode setting of Windows.

On Windows 11, the right-click menu and "Send to" are under **Show more options**. Hold down Shift while you right-click to
go straight there.

If you use `PackIt.exe` without installing it, open it once after you move it, so that Windows finds it again. Before you
delete it, switch off everything except dark mode.

## Privacy

PackIt collects nothing and has no accounts, advertisements or usage statistics. It uses the internet for one thing: once a day, when
you open its window, it asks GitHub for the newest version number. That question holds nothing about you, your files or the
version you have. As with any website, GitHub sees your IP address;
[GitHub's privacy statement](https://docs.github.com/en/site-policy/privacy-policies/github-general-privacy-statement) applies to that.

PackIt never downloads or installs anything by itself. To stop the question altogether, switch off **Tell me when there is a new
version** in the setup or in **Options**.

## Code signing policy

Releases are not signed yet. `docs/RELEASING.md` describes how that will work.

- **Author, reviewer and approver of releases:** [malanleroux](https://github.com/malanleroux)
- **Where releases come from:** from version 1.1.0 on, GitHub builds them from the source in this repository.

To check that a file really comes from here, use the [GitHub CLI](https://cli.github.com):

    gh attestation verify PackIt-Setup.exe --repo malanleroux/PackIt

## Build

    dotnet test
    dotnet publish src/PackIt -c Release -o publish

This needs the .NET 10 SDK, and Visual Studio with **Desktop development with C++** for the right-click menu.
`publish/PackIt.exe` runs on 64-bit Windows with nothing else installed. `publish/PackIt-Setup.exe` is the same program,
which installs itself when "setup" is in its name. `docs/RELEASING.md` explains how to make a release.
Keep `THIRD-PARTY-NOTICES.md` with `PackIt.exe` if you pass it on; the setup file contains it.

## Limits

- AES-256 zips may not open in Windows Explorer. If the recipient has nothing else, choose the file type Zip together with
  ZipCrypto, which is weak.
- Files cannot be added to or deleted from a 7z or TAR.GZ archive. Make a new one instead.
- TAR.GZ archives cannot have a password.
- Passwords for new `.packit` and `.zip` files must be unaccented, because programs disagree on how to encode other characters.
- Split archives, and encrypted zips that use LZMA or other rare compression methods, are not supported.
- **Send to** can pass on about 32,000 characters of file paths, often around 200 files. With more, Windows does nothing and
  shows no message. The PackIt submenu has no such limit.
- The PackIt submenu does not appear on drives. The submenu and **Un-PackIt** do not appear on PCs with an ARM processor.
- File Explorer keeps using the submenu's helper file, in `%LOCALAPPDATA%\PackIt`, until it restarts. If you switch the
  submenu and **Un-PackIt** off before that, PackIt deletes the file the next time you open it after the restart.
  Uninstalling moves the file to the folder for temporary files instead.

## Layout

- `src/PackIt.Core`: the engine, with no user interface; `Lzma` holds the public domain LZMA encoder by Igor Pavlov
- `src/PackIt`: the Windows Forms application, which is also the setup file; `Assets` holds the icon and the drawings it was made from
- `src/PackIt.Menu`: the small native DLL that File Explorer loads to show the PackIt submenu; `PackIt.exe` contains it
- `tests/PackIt.Tests`: tests; those that check compatibility need 7-Zip and are skipped without it

## License

PackIt is free to use, change and share under the [MIT license](LICENSE). The components it is built from have their own, in
`THIRD-PARTY-NOTICES.md`.
