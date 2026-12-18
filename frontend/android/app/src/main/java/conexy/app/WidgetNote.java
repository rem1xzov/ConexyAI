package conexy.app;

import android.content.Context;
import android.graphics.Color;
import android.util.JsonReader;
import android.util.JsonToken;
import android.widget.RemoteViews;

import org.json.JSONException;
import org.json.JSONObject;

import java.io.IOException;
import java.io.StringReader;

/** The complete agent widget format. It cannot describe views, intents, network requests or executable content. */
final class WidgetNote {
    final String title, body, style;
    WidgetNote(String title, String body, String style) {
        this.title = title; this.body = body; this.style = style;
    }

    static WidgetNote parse(String raw) throws IOException {
        // Even a completely escaped payload needs no more than this.
        if (raw == null || raw.length() > 4096) throw new IllegalArgumentException();
        String title = null, body = null, style = null;
        try (JsonReader r = new JsonReader(new StringReader(raw))) {
            r.setLenient(false);
            r.beginObject();
            while (r.hasNext()) {
                String key = r.nextName();
                if (r.peek() != JsonToken.STRING) throw new IllegalArgumentException();
                String value = r.nextString();
                switch (key) {
                    case "title":
                        if (title != null || !safe(value, 60, false)) throw new IllegalArgumentException();
                        title = value; break;
                    case "body":
                        if (body != null || !safe(value, 240, true)) throw new IllegalArgumentException();
                        body = value; break;
                    case "style":
                        if (style != null || !("paper".equals(value) || "mint".equals(value) || "night".equals(value))) {
                            throw new IllegalArgumentException();
                        }
                        style = value; break;
                    default: throw new IllegalArgumentException();
                }
            }
            r.endObject();
            if (r.peek() != JsonToken.END_DOCUMENT || title == null || body == null) throw new IllegalArgumentException();
        }
        return new WidgetNote(title, body, style == null ? "paper" : style);
    }

    static boolean safe(String s, int max, boolean multiline) {
        if (s.length() > max || s.trim().isEmpty()) return false;
        for (int i = 0; i < s.length();) {
            int cp = s.codePointAt(i);
            if ((Character.isISOControl(cp) && !(multiline && cp == '\n'))
                    || (cp >= 0xD800 && cp <= 0xDFFF)
                    || cp == 0x061C || cp == 0x200E || cp == 0x200F
                    || (cp >= 0x202A && cp <= 0x202E) || (cp >= 0x2066 && cp <= 0x2069)
                    || cp == 0x2028 || cp == 0x2029) return false;
            i += Character.charCount(cp);
        }
        return true;
    }

    String serialize() {
        try {
            return new JSONObject().put("title", title).put("body", body).put("style", style).toString();
        } catch (JSONException impossible) { throw new IllegalStateException(impossible); }
    }

    RemoteViews views(Context context) {
        RemoteViews v = new RemoteViews(context.getPackageName(), R.layout.widget_note);
        boolean dark = "night".equals(style);
        int bg = Color.parseColor(dark ? "#252730" : ("mint".equals(style) ? "#D5EADB" : "#F2ECDE"));
        int fg = Color.parseColor(dark ? "#FFF9EC" : "#232823");
        v.setInt(R.id.note_root, "setBackgroundColor", bg);
        v.setTextColor(R.id.note_title, fg);
        v.setTextColor(R.id.note_body, fg);
        v.setTextViewText(R.id.note_title, title);
        v.setTextViewText(R.id.note_body, body);
        return v;
    }
}
