using System.Runtime.CompilerServices;
using ConexyAI.Controller;

// MOBILE_UPDATE_SOURCE: версия APK для кнопки «Обновить приложение» берётся из манифеста зеркала
// (`/downloads/mobile.json`). Проверяем разбор: валидный манифест, префикс v, неполные и битые данные.
internal static class MobileUpdateTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("mobile update: the mirror manifest gives version and URL", ManifestAsync);
    }

    private static void Assert(bool condition, string message) => TestRegistry.Assert(condition, message);

    private static Task ManifestAsync()
    {
        var (version, url) = DeviceController.ParseMobileManifest(
            """{"version":"v1.0.8","url":"https://conexyai.ru/downloads/conexy-1.0.8.apk"}""");
        Assert(version == "1.0.8" && url == "https://conexyai.ru/downloads/conexy-1.0.8.apk",
            $"the manifest is parsed: {version} / {url}");

        Assert(DeviceController.ParseMobileManifest("""{"version":"1.0.8"}""") == (null, null),
            "a manifest without a URL is ignored");
        var (uVersion, uUrl) = DeviceController.ParseMobileManifest(
            """{"version":"1.0.8","updateUrl":"https://github.com/rem1xzov/ConexyAI/releases/download/v1.0.8/conexy-android.apk"}""");
        Assert(uVersion == "1.0.8" && uUrl == "https://github.com/rem1xzov/ConexyAI/releases/download/v1.0.8/conexy-android.apk",
            $"updateUrl is used when url is missing: {uVersion} / {uUrl}");
        Assert(DeviceController.ParseMobileManifest("""{"url":"https://x/y.apk"}""") == (null, null),
            "a manifest without a version is ignored");
        Assert(DeviceController.ParseMobileManifest("not json") == (null, null), "broken JSON is ignored");
        Assert(DeviceController.ParseMobileManifest("[]") == (null, null), "a non-object is ignored");
        Assert(DeviceController.ParseMobileManifest(null) == (null, null), "null is ignored");
        return Task.CompletedTask;
    }
}
