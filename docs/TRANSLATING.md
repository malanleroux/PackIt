# Translating PackIt

For anyone who wants to correct a translation or add a language. You need no programming knowledge to correct one.

An AI made the first translations. If something sounds wrong to you, it probably is: please change it.

## Correct a translation

The texts are in `src/PackIt.Core/Languages`, one file for each language. Each text is there in English, with the translation below it:

    The password is wrong, or the archive is damaged.
    = Das Passwort ist falsch, oder das Archiv ist beschädigt.

Change only the line that starts with `= `. On GitHub, open the file, choose the pencil, and propose your change. In these lines:

- `{0}`, `{1}` and `{0:N0}` become a name or a number. Keep all of them exactly so; their order may change.
- `\n` starts a new line.
- `&` comes before the letter that people can press together with Alt. Keep one, before a letter that no other text in the same window uses.
- `|` separates the forms for different numbers, such as `{0:N0} Datei|{0:N0} Dateien`. Polish has three: for 1, for 2 to 4, and for 5
  or more. Chinese and Japanese have one.
- Names of menus and buttons of Windows should be the ones that Windows itself uses in that language.

Lines that start with `#` are remarks.

## Add a language

1. Copy one of the files and name it after the code of the language, such as `sv.txt`. Translate every text.
2. Add the code and the name of the language, in the language itself, to `Languages` in `src/PackIt.Core/Texts.cs`.
3. If it does not have two forms, for 1 and for everything else, add its rule to `FormsIn` and `FormFor` in the same file.
4. Add the language to the list in `README.md`.

## Check it

`dotnet test --filter LanguageTests` finds texts that are missing, no longer used, or have lost a `{0}` or an `&`. Then start PackIt, choose
the language under **Options**, and look at each window.

The command line is not translated, so that scripts get the same answers everywhere.
