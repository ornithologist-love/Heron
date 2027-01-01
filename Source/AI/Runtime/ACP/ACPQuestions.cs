using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using static ExternalAgent;

internal static class ACPQuestions
{
    private const string CursorSkip = "__ask_question_skip__";

    // The UI returns display labels. Keep wire IDs on this request only, never infer them from positions.
    private sealed record Field(UserQuestion Question, Dictionary<string, string>? Values, JsonElement Schema = default)
    {
        public string[] Selected(UserAnswer answer) => answer.Selected.Select(label => Values![label]).ToArray();
    }

    private static string Read(JsonElement value, string key) => StringField(value, key) is { Length: > 0 } text
        ? text : throw new InvalidDataException("Missing ACP question field.");

    private static Field Choices(UserQuestion question, IEnumerable<(string Label, string Value)> entries, JsonElement schema = default)
    {
        var values = entries.ToDictionary(e => e.Label, e => e.Value, StringComparer.Ordinal);
        if (values.Count == 0 || values.Values.Distinct(StringComparer.Ordinal).Count() != values.Count)
            throw new InvalidDataException("Missing or duplicate ACP option IDs.");
        return new(question with { AllowCustom = false, Options = values.Keys.Select(label => new UserOption(label)).ToArray() },
            values, schema);
    }

    public static bool IsChoice(JsonElement data) =>
        data.TryGetProperty("toolCall", out var call) &&
        (StringField(call, "toolCallId")?.StartsWith("interaction_", StringComparison.Ordinal) == true ||
         data.GetProperty("options").EnumerateArray().Any(option => StringField(option, "optionId") == CursorSkip));

    public static async Task<object?> AnswerAsync(string method, JsonElement data, ITurnChannel channel, CancellationToken token)
    {
        Field[] fields = method switch
        {
            "cursor/ask_question" => CursorQuestions(data),
            "session/request_permission" => [LegacyChoice(data)],
            "elicitation/create" => Form(data),
            _ => throw new InvalidDataException("Unknown ACP question method.")
        };
        if (fields.Length == 0) return null;
        var answers = await channel.AskUserAsync(fields.Select(f => f.Question).ToArray(), token).WaitAsync(token);
        if (answers == null) return null;
        var byID = answers.ToDictionary(answer => answer.ID, StringComparer.Ordinal);
        if (method == "cursor/ask_question")
        {
            var selected = fields.Select(f => new
            {
                questionId = f.Question.ID, selectedOptionIds = f.Selected(byID[f.Question.ID])
            }).ToArray();
            return new { outcome = new { outcome = "answered", answers = selected } };
        }
        if (method == "session/request_permission")
        {
            var optionId = fields[0].Selected(byID[fields[0].Question.ID]).Single();
            return new { outcome = new { outcome = "selected", optionId } };
        }
        var content = new Dictionary<string, object>();
        foreach (var field in fields)
        {
            var question = field.Question;
            if (!byID.TryGetValue(question.ID, out var answer) || answer.Selected.Length == 0 && string.IsNullOrEmpty(answer.Custom))
            {
                if (question.Required) return null;
                continue;
            }
            content.Add(question.ID, FormValue(field, answer));
        }
        return new { action = "accept", content };
    }

    private static Field[] CursorQuestions(JsonElement data) =>
        data.GetProperty("questions").EnumerateArray().Select(q =>
            Choices(new(Read(q, "id"), Read(q, "prompt"), Header: StringField(data, "title"),
                    MultiSelect: q.TryGetProperty("allowMultiple", out var multiple) && multiple.GetBoolean(), Required: true),
                q.GetProperty("options").EnumerateArray().Select(o => (Read(o, "label"), Read(o, "id"))))).ToArray();

    // Older Antigravity and Cursor versions encode one question per permission request.
    // Even under full access these options are answers, not grants.
    private static Field LegacyChoice(JsonElement data)
    {
        var call = data.GetProperty("toolCall");
        var options = data.GetProperty("options").EnumerateArray().ToArray();
        if (StringField(call, "kind") is not (null or "other" or "think") ||
            options.Any(o => StringField(o, "kind") is not ("allow_once" or "reject_once")))
            throw new InvalidDataException("Invalid ACP question options.");
        var title = Read(call, "title");
        var prompt = title;
        if (options.Any(o => StringField(o, "optionId") == CursorSkip) && call.TryGetProperty("content", out var content))
            foreach (var block in content.EnumerateArray())
                if (block.TryGetProperty("content", out var text) && StringField(text, "text") is { Length: > 0 } question)
                { prompt = question; break; }
        return Choices(new(Read(call, "toolCallId"), prompt, Header: title != prompt ? title : null, Required: true),
            options.Where(o => StringField(o, "optionId") != CursorSkip).Select(o => (Read(o, "name"), Read(o, "optionId"))));
    }

    private static Field[] Form(JsonElement data)
    {
        var message = Read(data, "message");
        var schema = data.GetProperty("requestedSchema");
        if (StringField(schema, "type") != "object") throw new InvalidDataException("Invalid ACP form schema.");
        var required = schema.TryGetProperty("required", out var keys) && keys.ValueKind != JsonValueKind.Null
            ? keys.EnumerateArray().Select(k => k.GetString()).ToHashSet(StringComparer.Ordinal) : [];
        var properties = schema.GetProperty("properties");
        var single = properties.GetPropertyCount() == 1;
        var fields = new List<Field>();
        foreach (var entry in properties.EnumerateObject())
        {
            var name = entry.Name;
            var property = entry.Value;
            var type = Read(property, "type");
            var title = StringField(property, "title") ?? (single ? message : name);
            var description = StringField(property, "description");
            var question = new UserQuestion(name, single ? message : title, Header: title == message ? null : single ? title : message,
                MultiSelect: type == "array", Detail: description, Required: required.Contains(name));
            var choices = type == "array" ? property.GetProperty("items") : property;
            if (type == "boolean")
                fields.Add(Choices(question, [("true", "true"), ("false", "false")], property));
            else if (type is "array" or "string" && choices.TryGetProperty("enum", out var values))
                fields.Add(Choices(question, values.EnumerateArray().Select(v => (v.GetString()!, v.GetString()!)), property));
            else if (type is "array" or "string" && choices.TryGetProperty(type == "array" ? "anyOf" : "oneOf", out var titled))
                fields.Add(Choices(question, titled.EnumerateArray().Select(o => (Read(o, "title"), Read(o, "const"))), property));
            else if (type is "string" or "integer" or "number" && !Sensitive(name, message, title, description, property))
                fields.Add(new(question, null, property));
            else throw new InvalidDataException("Unsupported ACP form field.");
        }
        if (required.Any(key => key == null || !properties.TryGetProperty(key, out _))) throw new InvalidDataException("Invalid ACP required fields.");
        return fields.ToArray();
    }

    // ACP form mode is for non-sensitive input only. This client does not advertise URL mode.
    private static bool Sensitive(string name, string message, string title, string? description, JsonElement property) =>
        property.TryGetProperty("writeOnly", out var writeOnly) && writeOnly.ValueKind == JsonValueKind.True ||
        name.ToLowerInvariant() is "token" or "pin" or "otp" or "authorization" ||
        Regex.IsMatch($"{name} {message} {title} {description} {StringField(property, "format")}",
            @"password|passphrase|secret|credential|api[ _-]?key|private[ _-]?key|(?:access|refresh|auth)[ _-]?token|recovery[ _-]?code|credit[ _-]?card|密码|密钥|令牌|验证码",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static object FormValue(Field field, UserAnswer answer)
    {
        var schema = field.Schema;
        var type = Read(schema, "type");
        if (type == "array")
        {
            var items = field.Selected(answer);
            CheckBounds(items.Length, "minItems", "maxItems");
            return items;
        }
        var value = field.Values == null ? answer.Custom! : field.Selected(answer).Single();
        if (type == "boolean") return bool.Parse(value);
        if (type == "string")
        {
            CheckBounds(value.EnumerateRunes().Count(), "minLength", "maxLength");
            return value;
        }
        var number = decimal.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (type == "integer" && decimal.Truncate(number) != number) throw new InvalidDataException("Expected an ACP integer.");
        CheckBounds(number, "minimum", "maximum");
        return number;

        void CheckBounds(decimal actual, string minimum, string maximum)
        {
            if (schema.TryGetProperty(minimum, out var min) && min.ValueKind == JsonValueKind.Number && actual < min.GetDecimal() ||
                schema.TryGetProperty(maximum, out var max) && max.ValueKind == JsonValueKind.Number && actual > max.GetDecimal())
                throw new InvalidDataException("ACP answer outside the requested range.");
        }
    }
}
