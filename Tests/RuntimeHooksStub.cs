namespace FastAssetBundleLoader;

// Only the logger is substituted. These tests do not simulate Harmony or Unity loading.
internal static class RuntimeHooks
{
    internal static TestLogger Logger { get; } = new();

    internal sealed class TestLogger
    {
        public void LogInfo(object message) { }
        public void LogWarning(object message) { }
    }
}
