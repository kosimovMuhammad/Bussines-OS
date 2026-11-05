using System.Text.Json;
using BusinessOS.Application.ViewModels.WhatsApp;

namespace BusinessOS.Application.Services;

public static class WhatsAppWebhookParser
{
    public static IReadOnlyList<IncomingWhatsAppMessage> ExtractIncomingMessages(string rawJson)
    {
        var results = new List<IncomingWhatsAppMessage>();

        using var doc = JsonDocument.Parse(rawJson);
        if (!doc.RootElement.TryGetProperty("entry", out var entries))
        {
            return results;
        }

        foreach (var entry in entries.EnumerateArray())
        {
            if (!entry.TryGetProperty("changes", out var changes))
            {
                continue;
            }

            foreach (var change in changes.EnumerateArray())
            {
                if (!change.TryGetProperty("value", out var value))
                {
                    continue;
                }

                var phoneNumberId = value.TryGetProperty("metadata", out var metadata) &&
                    metadata.TryGetProperty("phone_number_id", out var pni)
                    ? pni.GetString() ?? string.Empty
                    : string.Empty;

                if (!value.TryGetProperty("messages", out var messages))
                {
                    continue;
                }

                // wa_id -> profile.name for the senders in this change.
                var profileNames = new Dictionary<string, string>();
                if (value.TryGetProperty("contacts", out var contacts) && contacts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var contact in contacts.EnumerateArray())
                    {
                        var waId = contact.TryGetProperty("wa_id", out var w) ? w.GetString() : null;
                        var profileName = contact.TryGetProperty("profile", out var p) && p.TryGetProperty("name", out var n) ? n.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(waId) && !string.IsNullOrWhiteSpace(profileName))
                        {
                            profileNames[waId] = profileName.Trim();
                        }
                    }
                }

                foreach (var message in messages.EnumerateArray())
                {
                    if (message.TryGetProperty("type", out var messageType) && messageType.GetString() == "reaction")
                    {
                        continue; // handled by ExtractIncomingReactions
                    }

                    var from = message.TryGetProperty("from", out var f) ? f.GetString() ?? string.Empty : string.Empty;
                    var id = message.TryGetProperty("id", out var i) ? i.GetString() ?? string.Empty : string.Empty;
                    var text = message.TryGetProperty("text", out var t) && t.TryGetProperty("body", out var body)
                        ? body.GetString() ?? string.Empty
                        : string.Empty;
                    var timestamp = message.TryGetProperty("timestamp", out var ts) && long.TryParse(ts.GetString(), out var unixSeconds)
                        ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime
                        : DateTime.UtcNow;

                    if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(id))
                    {
                        continue;
                    }

                    IncomingWhatsAppMedia? mediaItem = null;
                    var kind = message.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
                    if (kind is "image" or "video" or "audio" or "document" or "sticker" && message.TryGetProperty(kind, out var node) && node.TryGetProperty("id", out var mediaId) && mediaId.GetString() is { Length: > 0 } mid)
                    {
                        mediaItem = new IncomingWhatsAppMedia(
                            kind, mid,
                            node.TryGetProperty("mime_type", out var mt) ? mt.GetString() : null,
                            node.TryGetProperty("filename", out var fn) ? fn.GetString() : null,
                            node.TryGetProperty("voice", out var voice) && voice.ValueKind == JsonValueKind.True);
                        if (text.Length == 0 && node.TryGetProperty("caption", out var caption))
                        {
                            text = caption.GetString() ?? string.Empty;
                        }
                    }

                    results.Add(new IncomingWhatsAppMessage(id, phoneNumberId, from, text, timestamp, profileNames.GetValueOrDefault(from), mediaItem));
                }
            }
        }

        return results;
    }

    // type "reaction": { "reaction": { "message_id": "wamid...", "emoji": "..." } } - emoji absent/empty = removed.
    // (Inbound reaction payloads are not spelled out on the pages checked on 2026-11-06; this follows Meta's
    // message-type convention and ignores anything that does not have both ids.)
    public static IReadOnlyList<IncomingWhatsAppReaction> ExtractIncomingReactions(string rawJson)
    {
        var results = new List<IncomingWhatsAppReaction>();
        using var doc = JsonDocument.Parse(rawJson);
        if (!doc.RootElement.TryGetProperty("entry", out var entries))
        {
            return results;
        }

        foreach (var entry in entries.EnumerateArray())
        {
            if (!entry.TryGetProperty("changes", out var changes))
            {
                continue;
            }

            foreach (var change in changes.EnumerateArray())
            {
                if (!change.TryGetProperty("value", out var value) || !value.TryGetProperty("messages", out var messages))
                {
                    continue;
                }

                var phoneNumberId = value.TryGetProperty("metadata", out var metadata) && metadata.TryGetProperty("phone_number_id", out var pni) ? pni.GetString() ?? string.Empty : string.Empty;
                foreach (var message in messages.EnumerateArray())
                {
                    if (!message.TryGetProperty("type", out var type) || type.GetString() != "reaction" || !message.TryGetProperty("reaction", out var reaction))
                    {
                        continue;
                    }

                    var from = message.TryGetProperty("from", out var f) ? f.GetString() : null;
                    var target = reaction.TryGetProperty("message_id", out var t) ? t.GetString() : null;
                    var emoji = reaction.TryGetProperty("emoji", out var e) ? e.GetString() ?? string.Empty : string.Empty;
                    if (!string.IsNullOrEmpty(from) && !string.IsNullOrEmpty(target))
                    {
                        results.Add(new IncomingWhatsAppReaction(phoneNumberId, from, target, emoji));
                    }
                }
            }
        }

        return results;
    }
}
