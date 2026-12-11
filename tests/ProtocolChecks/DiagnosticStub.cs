namespace CloudLitePlayer.Services;

// Protocol checks never write application logs or user state.
public static class DiagnosticLogger
{
    public static void Warn(string category, string message) { }
}
