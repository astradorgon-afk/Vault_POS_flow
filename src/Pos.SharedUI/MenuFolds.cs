namespace Pos.SharedUI;

/// <summary>
/// Which sections of the main menu are folded. A person's own choice is kept;
/// the section holding the page they just opened always shows, so the menu
/// never hides where they are.
/// </summary>
public sealed class MenuFolds
{
    /// <summary>The browser storage key both the online and the offline menu use.</summary>
    public const string StorageKey = "vaultflow.menu.sections";

    private readonly Dictionary<string, bool> chosen = new(StringComparer.Ordinal);
    private string? arrived;
    private string? shown;

    /// <summary>Gets whether a section shows its links.</summary>
    /// <param name="section">The section name.</param>
    /// <param name="openByDefault">Whether it shows before anyone has chosen.</param>
    /// <returns>True when the section is open.</returns>
    public bool IsOpen(string section, bool openByDefault)
        => section == shown || (chosen.TryGetValue(section, out bool open) ? open : openByDefault);

    /// <summary>Opens or folds a section and remembers it.</summary>
    /// <param name="section">The section name.</param>
    /// <param name="openByDefault">Whether it shows before anyone has chosen.</param>
    public void Toggle(string section, bool openByDefault)
    {
        chosen[section] = !IsOpen(section, openByDefault);
        if (section == shown)
        {
            shown = null;
        }
    }

    /// <summary>Notes the section of the page on screen and shows it on arrival.</summary>
    /// <param name="section">The section, or null for a page that is in none.</param>
    public void Arrive(string? section)
    {
        if (section is null || section == arrived)
        {
            return;
        }

        arrived = section;
        shown = section;
    }

    /// <summary>Writes the choices as text for browser storage.</summary>
    /// <returns>One "name=1" or "name=0" per line.</returns>
    public string Save()
        => string.Join('\n', chosen.Select(choice => $"{choice.Key}={(choice.Value ? '1' : '0')}"));

    /// <summary>Reads choices written by <see cref="Save"/>; anything unreadable is ignored.</summary>
    /// <param name="saved">The stored text, or null when nothing was stored.</param>
    public void Load(string? saved)
    {
        foreach (string line in (saved ?? string.Empty).Split('\n'))
        {
            int split = line.LastIndexOf('=');
            if (split > 0 && line[(split + 1)..] is "0" or "1")
            {
                chosen[line[..split]] = line[^1] == '1';
            }
        }
    }
}
