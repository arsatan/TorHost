public static class OnionAddressReader
{
    public static string Get(string torPath)
    {
        var path = Path.Combine(torPath, "hidden_service", "hostname");
        try
        {
            if (!File.Exists(path))
                return string.Empty;

            return (File.ReadAllText(path) ?? string.Empty)
                .Replace("\r", string.Empty)
                .Replace("\n", string.Empty)
                .Trim();
        }
        catch
        {
            return string.Empty;
        }
    }
}
