using System.Reflection;
using PackIt.Core;

namespace PackIt.Cli;

internal static class Help
{
    public static string Version => "PackIt " + Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];

    private static string Words<TEnum>(string? more = null) where TEnum : struct, Enum => string.Join(", ", Arguments.WordsFor<TEnum>().Concat(more is null ? [] : [more]));

    public static string Text => $"""
        {Version}

        {T("Usage:")}
          packit add <archive> <files...>        {T("Makes an archive, or adds to one.")}
          packit extract <archive> [items...]    {T("Extracts everything, or only some items.")}
          packit list <archive> [items...]       {T("Shows what is in an archive.")}
          packit test <archives...>              {T("Checks archives for damage.")}
          packit delete <archive> <items...>     {T("Deletes items from an archive.")}
          packit rename <archive> <item> <name>  {T("Gives an item another name, or moves it.")}
          packit repair <archive>                {T("Saves what is still intact in a damaged archive.")}
          packit help, packit version

        {T("The extension decides the type of a new archive:")} {string.Join(", ", ArchiveNames.NewExtensions)}
        {T("In names, * and ? stand for other characters. Inside an archive, ** stands for any folders.")}

        {T("Options:")}
          --to <folder>           {T("Where to extract to. For repair: the name of the new archive.")}
          --existing <choice>     {T("What to do with files that are there already:")} ask, replace, skip, keep
          --into <folder>         {T("The folder in the archive to add to.")}
          --level <level>         {Words<ZipLevel>()}
          --method <method>       {T("For zips:")} {Words<PackMethod>()}
          --encryption <kind>     {T("For zips:")} {Words<ZipEncryptionMethod>(Arguments.NoEncryption)}
          --split <size>          {T("Cuts a new archive into files of this size, such as 20MB or 4GB.")}
          --password              {T("Asks for a password.")}
          --password-from <file>  {T("Takes the password from the first line of a file, or with - from another program.")}
          --quiet                 {T("Shows only problems.")}
          --json                  {T("Shows the list as JSON, for other programs.")}
          --                      {T("What comes after this is a name, even if it starts with a dash.")}

        {T("The program returns 0 if all went well, 1 if there were problems with some files, 2 if it failed, 3 if a password is missing or wrong, and 130 if it was stopped.")}
        """;
}
