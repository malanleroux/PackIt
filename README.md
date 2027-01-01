# PackIt

A free, open-source Windows program for creating and extracting archives. It is built from open-source
components that are free to use, also commercially. `THIRD-PARTY-NOTICES.md` lists them.

| | Formats |
|---|---|
| Create and change | ZIP and PACKIT (optional AES-256 or ZipCrypto password), 7z (optional AES-256 password, which also hides the file names) and TAR.GZ |
| Create | Programs (`.exe`) that unpack themselves, and archives split into several files |
| Open and extract | All of these, RAR, ISO, CAB, TAR, and single files or TARs compressed as GZ, BZ2, XZ, ZST, LZ, LZMA or Z |
| Repair | ZIP, PACKIT, TAR and TAR.GZ |

## Install

Run `PackIt-Setup.exe`. It installs PackIt for your own Windows account and needs no administrator rights.

- **Update:** PackIt tells you when there is a new version. Close PackIt and run the newer setup file. Your options stay as they are.
- **Uninstall:** in Windows, go to **Settings > Apps > Installed apps**. This also removes PackIt from File Explorer. Your
  archives stay.

The setup file has no digital signature. If it was downloaded, Windows may warn about it; choose **More info > Run anyway**.
Some company PCs do not allow unsigned programs at all.

You can also use `PackIt.exe` by itself without installing it.

For PCs with an ARM processor there are `PackIt-Setup-arm64.exe` and `PackIt-arm64.exe`. The others also run on those PCs, but
more slowly and without the right-click menu and **Un-PackIt**.

## Use

Drop files on the window to compress them, or an archive to open it.

With an archive open, you can:

- drag files out of the window, or copy them with Ctrl+C and paste them in File Explorer;
- search in all its folders with Ctrl+F; `*` and `?` stand for other characters;
- see pictures and texts beside the list with **Preview**;
- add files, make folders, rename with F2, and delete, unless it is a type that PackIt only reads;
- check it for damage with **Test**. If it is damaged, PackIt offers to put what is still intact into a new archive.

New archives are `.packit` files, unless you choose another type under **File type**. A `.packit` file is a normal zip with another
name: someone without PackIt can rename it to `.zip` and open it with any zip program.

| File type | Method | Choose it for |
|---|---|---|
| `.packit`, `.zip` | Deflate | Archives that open everywhere |
| `.packit`, `.zip` | Zstandard | Smaller archives that are still made fast. Windows Explorer and older programs cannot open them |
| `.7z` | LZMA2 | The smallest archives. They take longer to make, and need 7-Zip, PackIt or a similar program |
| `.tar.gz` | Deflate | Linux and Mac |
| `.exe` | Deflate or Zstandard | People on Windows without a zip program: it unpacks itself. It adds about 8 MB, and mail programs often block `.exe` files |

To send a large archive in pieces, choose a size under **Split into files of**. The files are then called `.001`, `.002` and so
on. Keep them in one folder and open the first. PackIt also opens split archives of other programs.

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
- **Let me use PackIt in a terminal** makes the command `packit` work in new terminal windows. See [Command line](#command-line).
- **Tell me when there is a new version** shows a link at the bottom of the window. **Check now** looks right away.
- **Dark mode** is On, Off or System value, which follows the dark mode setting of Windows.
- **Language** is the language of Windows, unless you choose another. There are English, Afrikaans, Chinese (simplified), Dutch,
  French, German, Italian, Japanese, Polish, Portuguese (Brazil) and Spanish. An AI made the translations, and nobody who speaks
  these languages has checked them yet. `docs/TRANSLATING.md` explains how to correct them.

On Windows 11, the right-click menu and "Send to" are under **Show more options**. Hold down Shift while you right-click to
go straight there.

If you use `PackIt.exe` without installing it, open it once after you move it, so that Windows finds it again. Before you
delete it, switch off everything except dark mode and language.

## Command line

Switch on **Let me use PackIt in a terminal** under **Options**, open a new terminal window and type `packit help`. Some examples:

    packit add backup.7z Documents Photos --level maximum --password
    packit add big.zip Videos --split 4GB
    packit extract backup.7z --to D:\Restored --existing keep
    packit extract photos.zip "Summer/*.jpg"
    packit list backup.7z --password --json
    packit repair damaged.zip

PackIt does not accept a password as part of the command, because other programs can read it there. It asks for it, or takes it
from a file with `--password-from`. The command line is always in English, so that scripts get the same answers everywhere.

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

This needs the .NET 10 SDK, and Visual Studio with **Desktop development with C++** for the right-click menu and the command line.
`publish/PackIt.exe` runs on 64-bit Windows with nothing else installed. `publish/PackIt-Setup.exe` is the same program,
which installs itself when "setup" is in its name. `docs/RELEASING.md` explains how to make a release.
Keep `THIRD-PARTY-NOTICES.md` with `PackIt.exe` if you pass it on; the setup file contains it.

## Limits

- AES-256 zips may not open in Windows Explorer. If the recipient has nothing else, choose the file type Zip together with
  ZipCrypto, which is weak.
- TAR.GZ archives cannot have a password, and a 7z archive without one cannot get one later. Make a new one instead.
- Split archives, and programs that unpack themselves, cannot be changed. Programs cannot be split or be larger than 4 GB, which is
  a limit of Windows.
- 7z and RAR archives cannot be repaired. The files in them that are not damaged can still be extracted.
- A link in a TAR archive becomes a copy of the file it points to. A link to a folder, or to something outside the archive, is left
  out, and PackIt tells you so. The same goes for files that were packed with the `--sparse` option of `tar`.
- Files that are spread over several CAB files cannot be extracted, nor can CABs with the rare Quantum compression.
- Accented letters in the password of a `.packit` or `.zip` file can be a problem for other programs, because they disagree on how
  to write them. PackIt writes them as 7-Zip reads them, and reads all three ways that are in use.
- Encrypted zips that use LZMA or other rare compression methods are not supported.
- If you close PackIt within an hour after dragging or copying files out of an archive, the copies stay in the folder for temporary
  files, so that they can still be pasted. They go the next time you open PackIt a day or more later, or when you uninstall it.
- **Send to** can pass on about 32,000 characters of file paths, often around 200 files. With more, Windows does nothing and
  shows no message. The PackIt submenu has no such limit.
- The PackIt submenu does not appear on drives. On Windows 11 it is under **Show more options**, because Windows only accepts
  programs with a digital signature in the first menu.
- File Explorer keeps using the submenu's helper file, in `%LOCALAPPDATA%\PackIt`, until it restarts. If you switch the
  submenu and **Un-PackIt** off before that, PackIt deletes the file the next time you open it after the restart.
  Uninstalling moves the file to the folder for temporary files instead.

## Layout

- `src/PackIt.Core`: the engine, with no user interface; `Lzma` holds the public domain LZMA encoder by Igor Pavlov, and
  `Languages` the translations
- `src/PackIt`: the Windows Forms application, which is also the setup file; `Assets` holds the icon and the drawings it was made from
- `src/PackIt.Menu`: the small native DLL that File Explorer loads to show the PackIt submenu; `PackIt.exe` contains it
- `src/PackIt.Console`: `packit.exe`, the command line, which is also the start of every file that unpacks itself; `PackIt.exe`
  contains it
- `tests/PackIt.Tests`: tests; those that check compatibility need 7-Zip and are skipped without it

## License

PackIt is free to use, change and share under the [MIT license](LICENSE). The components it is built from have their own, in
`THIRD-PARTY-NOTICES.md`.
