namespace Tokama.Shared.Text;

/// <summary>How long a video or an episode plays, as the lists say it.</summary>
public static class LengthText
{
    /// <summary><c>52 min</c>, <c>1 h</c>, <c>1 h 22 min</c>.</summary>
    public static string Played(int minutes) => FormattableString.Invariant(
        $"{(minutes < 60 ? $"{minutes} min" : minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes / 60} h {minutes % 60} min")}");
}
