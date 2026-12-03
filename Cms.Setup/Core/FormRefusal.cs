namespace Cms.Setup.Core;

/// <summary>
/// The red text next to the main button (Install / Update) of the PC setup when a press refuses the address or the code:
/// the local address (ServerAddress.LocalAddressError, Windows test 2026-12-01 LOW 2) and the code that the server does not
/// accept (CodeCheck.RefusedText, LOW 5). A refusal belongs to the address and the code of its press. An edit of the
/// address or the code, or a new address from the search, makes it stale: it goes at once (Windows test 2026-12-03,
/// defect 2: the local-address text stayed next to a green "Found on this network"). An edit that gives the same
/// normalised address and the same code keeps it (the ruling of LOW 5: the next press gives the same answer).
/// </summary>
public sealed class FormRefusal
{
    private string? _url;
    private string? _code;

    /// <summary>The red text, or "" when no refusal shows.</summary>
    public string Text { get; private set; } = "";

    /// <summary>A press refuses <paramref name="url"/> (normalised) with <paramref name="code"/>. Returns the text for the form.</summary>
    public string Refuse(string text, string url, string? code)
    {
        Text = text;
        _url = url;
        _code = code ?? "";
        return text;
    }

    /// <summary>A new press of the main button: no refusal shows.</summary>
    public void Reset()
    {
        Text = "";
        _url = null;
        _code = null;
    }

    /// <summary>After an edit of the address or the code: true when the refusal is stale and goes (Text is "" then).</summary>
    public bool ClearIfStale(string? addressText, string? codeText)
    {
        if (_url == null || CodeCheck.ResultHolds(_url, _code, addressText, codeText)) return false;
        Reset();
        return true;
    }
}
