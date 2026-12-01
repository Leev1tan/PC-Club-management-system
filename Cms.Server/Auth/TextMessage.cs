using System.Text.Json;

namespace Cms.Server.Auth;

/// <summary>
/// A text that the admin UI translates (UA and EN), stored next to the text in the club language (ledger rows) or in
/// English (audit rows), which stays for old clients, the CSV exports and the rows of older versions.
///   Key  = "base" or "base+part+part": keys of the admin UI dictionary (admin-ui/app/i18n.ts, msg). The UI joins the
///          texts of the base and the parts; a part is an optional piece such as ", discount 10%".
///   Args = raw values (strings, numbers, null). The UI formats them by the template: {amount:money}, {method:method},
///          {player:who}, {percent:pct}; a plain {name} is the value as it is.
/// The UI shows the stored text when it has no template for a key (an older or a newer server).
/// </summary>
public sealed record TextMessage(string Key, IReadOnlyDictionary<string, object?> Args)
{
    public const int MaxKeyLength = 200;
    public const int MaxArgsLength = 2000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>A message with the public properties of <paramref name="args"/> (an anonymous object) as its arguments.</summary>
    public static TextMessage Of(string key, object? args = null)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (args != null)
            foreach (var p in args.GetType().GetProperties())
                values[p.Name] = p.GetValue(args);
        return new TextMessage(key, values);
    }

    /// <summary>Adds an optional part (the UI joins its text after the base) when <paramref name="when"/> is true.</summary>
    public TextMessage Plus(string part, bool when = true) => when ? this with { Key = Key + "+" + part } : this;

    /// <summary>Adds more arguments (an anonymous object).</summary>
    public TextMessage With(object args)
    {
        var values = new Dictionary<string, object?>(Args, StringComparer.Ordinal);
        foreach (var p in args.GetType().GetProperties()) values[p.Name] = p.GetValue(args);
        return this with { Args = values };
    }

    /// <summary>The arguments as stored (JSON object); a value that is too long is cut so the JSON stays valid.</summary>
    public string ArgsJson()
    {
        var json = JsonSerializer.Serialize(Args, Json);
        if (json.Length <= MaxArgsLength) return json;
        var cut = Args.ToDictionary(a => a.Key, a => a.Value is string s && s.Length > 200 ? (object?)(s[..200] + "…") : a.Value);
        json = JsonSerializer.Serialize(cut, Json);
        return json.Length <= MaxArgsLength ? json : "{}";
    }
}
