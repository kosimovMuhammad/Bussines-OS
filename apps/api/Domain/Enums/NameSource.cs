namespace BusinessOS.Domain.Enums;

// Who decided a contact's name. Stored as int - append only, never renumber.
// Manual = 0 on purpose: every contact that existed before this column keeps its name untouched. Only
// contacts the system created itself from a chat (and the migration marks as such) are Auto, and only
// Auto names may ever be replaced by a name fetched from the provider.
public enum NameSource
{
    Manual = 0,
    Auto = 1,
}
