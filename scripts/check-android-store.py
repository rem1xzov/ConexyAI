#!/usr/bin/env python3
"""Check an APK/AAB's decoded AndroidManifest.xml and actual bundled channel marker."""
import argparse
import json
import sys
import xml.etree.ElementTree as ET
import zipfile

ANDROID = "{http://schemas.android.com/apk/res/android}"
PLAY_MARKER = "ConexyPlayStore/1"
FORBIDDEN = {
    "ACCESS_BACKGROUND_LOCATION", "ACCESS_COARSE_LOCATION", "ACCESS_FINE_LOCATION",
    "BIND_ACCESSIBILITY_SERVICE", "BIND_NOTIFICATION_LISTENER_SERVICE",
    "CAPTURE_VIDEO_OUTPUT", "FOREGROUND_SERVICE_MEDIA_PROJECTION", "INJECT_EVENTS",
    "KILL_BACKGROUND_PROCESSES", "MANAGE_EXTERNAL_STORAGE", "PACKAGE_USAGE_STATS",
    "QUERY_ALL_PACKAGES", "READ_CONTACTS", "READ_MEDIA_AUDIO", "READ_MEDIA_IMAGES",
    "READ_MEDIA_VIDEO", "READ_MEDIA_VISUAL_USER_SELECTED", "READ_EXTERNAL_STORAGE",
    "REQUEST_DELETE_PACKAGES", "REQUEST_IGNORE_BATTERY_OPTIMIZATIONS",
    "SET_WALLPAPER", "SYSTEM_ALERT_WINDOW", "WRITE_SETTINGS",
}


def problems(manifest, marker, channel):
    errors = []
    for element in manifest.iter():
        declared = element.get(ANDROID + "name", "")
        for attr in ("name", "permission", "readPermission", "writePermission"):
            permission = element.get(ANDROID + attr, "").removeprefix("android.permission.")
            if permission in FORBIDDEN or (permission == "REQUEST_INSTALL_PACKAGES" and channel != "direct"):
                errors.append(f"Disallowed Android capability: {permission}")
        if element.tag.startswith("uses-permission") and declared == "android.permission.WRITE_EXTERNAL_STORAGE":
            if element.get(ANDROID + "maxSdkVersion") != "28":
                errors.append("Legacy user-initiated exports must limit storage permission to API 28")
        if element.tag == "action" and declared in {
            "android.accessibilityservice.AccessibilityService",
            "android.service.notification.NotificationListenerService",
        }:
            errors.append(f"Disallowed Android control service: {declared}")
        if element.tag == "service" and "mediaProjection" in element.get(ANDROID + "foregroundServiceType", "").split("|"):
            errors.append("Disallowed screen capture service")
    target = manifest.find("uses-sdk")
    target_sdk = target.get(ANDROID + "targetSdkVersion", "0") if target is not None else "0"
    if not target_sdk.isdecimal() or int(target_sdk) < 36:
        errors.append("Target SDK must be at least 36")
    widget = any(node.get(ANDROID + "name") == "android.appwidget.provider" for node in manifest.iter("meta-data"))
    if not widget:
        errors.append("No Android home-screen widget provider in the release manifest")
    if marker != (PLAY_MARKER if channel == "play" else None):
        errors.append(f"Bundled WebView distribution marker does not match {channel}")
    return sorted(set(errors))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--channel", choices=("play", "rustore", "direct"), required=True)
    parser.add_argument("--manifest", required=True, help="Decoded manifest taken from the same package")
    parser.add_argument("package", help="Built APK or AAB")
    args = parser.parse_args()
    with zipfile.ZipFile(args.package) as package:
        entries = [p for p in package.namelist() if p in
                   ("assets/capacitor.config.json", "base/assets/capacitor.config.json")]
        if len(entries) != 1:
            sys.exit("Exactly one packaged Capacitor config is required")
        app_config = json.loads(package.read(entries[0]))
    marker = app_config.get("android", {}).get("appendUserAgent", app_config.get("appendUserAgent"))
    errors = problems(ET.parse(args.manifest).getroot(), marker, args.channel)
    if errors:
        sys.exit("\n".join(errors))
    print(f"PASS: store permission and channel checks ({args.channel})")


if __name__ == "__main__":
    main()
