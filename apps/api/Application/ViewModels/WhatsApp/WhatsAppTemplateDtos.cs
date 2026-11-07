namespace BusinessOS.Application.ViewModels.WhatsApp;

// ---- what Meta returns for GET /{waba}/message_templates (provider level) ----
public record WhatsAppTemplateButtonInfo(string Type, string? Text, string? Url);

public record WhatsAppTemplateInfo(
    string Name, string Language, string Category, string Status,
    string? HeaderFormat, string? HeaderText, string BodyText, string? FooterText,
    IReadOnlyList<WhatsAppTemplateButtonInfo> Buttons);

// ---- parameters of a template send (provider level): component type "header" | "body"; parameter type text | image | video | document ----
public record WhatsAppTemplateParameter(string Type, string Value, string? Name = null);

public record WhatsAppTemplateComponent(string Type, IReadOnlyList<WhatsAppTemplateParameter> Parameters);

// ---- API: GET /whatsapp/templates (approved templates only) ----
// Variables are the BODY placeholders in order of appearance: "1","2",... for positional templates, or the names for
// named templates ({{first_name}}). HeaderVariables is the same for a TEXT header. HeaderFormat is TEXT | IMAGE | VIDEO |
// DOCUMENT | LOCATION (media headers need headerMediaUrl when sending).
public record WhatsAppTemplateButtonDto(string Type, string? Text, string? Url);

public record WhatsAppTemplateDto(
    string Name, string LanguageCode, string Category, string Status, string BodyText,
    IReadOnlyList<string> Variables, string VariableFormat,
    string? HeaderFormat, string? HeaderText, IReadOnlyList<string> HeaderVariables,
    string? FooterText, IReadOnlyList<WhatsAppTemplateButtonDto> Buttons);
