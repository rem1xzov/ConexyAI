package conexy.app;

import static org.junit.Assert.*;
import org.junit.Test;

/** Runs on Android's real JsonReader (connectedDebugAndroidTest), not the android.jar test stub. */
public class WidgetNoteTest {
    private static void invalid(String json) {
        try {
            WidgetNote.parse(json);
        } catch (Exception expected) { return; }
        fail("Invalid widget specification accepted");
    }

    @Test public void normalTextIsLosslessAndCanNeverSupplyActions() throws Exception {
        WidgetNote n = WidgetNote.parse("{\"title\":\"Спринт\",\"body\":\"А & Б\\n<em>текст</em> 🌱\"}");
        assertEquals("paper", n.style);
        assertEquals("Спринт", n.title);
        assertEquals("А & Б\n<em>текст</em> 🌱", WidgetNote.parse(n.serialize()).body);
        for (String style : new String[] {"mint", "night", "paper"}) {
            assertEquals(style, WidgetNote.parse("{\"title\":\"T\",\"body\":\"B\",\"style\":\""+style+"\"}").style);
        }
    }

    @Test public void rejectsUnknownFieldsTypesDuplicatesAndExecutableSlots() {
        for (String json : new String[] {
                "{}", "[]", "{\"title\":null,\"body\":\"B\"}", "{\"title\":true,\"body\":\"B\"}",
                "{\"title\":\"A\",\"title\":\"B\",\"body\":\"C\"}", "{\"title\":\"T\",\"body\":7}",
                "{\"title\":\"T\",\"body\":\"B\",\"style\":\"custom\"}",
                "{\"title\":\"T\",\"body\":\"B\",\"tapUrl\":\"https://example.invalid\"}",
                "{\"title\":\"T\",\"body\":\"B\",\"script\":\"x\"}", "{\"title\":\"T\",\"body\":\"B\"} {}"
        }) invalid(json);
    }

    @Test public void rejectsOverlengthControlsAndEmptyText() throws Exception {
        String title = new String(new char[60]).replace('\0', 'A');
        String body = new String(new char[240]).replace('\0', 'Б');
        String ok = "{\"title\":\"" + title + "\",\"body\":\"" + body + "\"}";
        assertEquals(body, WidgetNote.parse(ok).body);
        invalid(ok.replace(title, title+"!")); invalid(ok.replace(body, body+"!"));
        invalid("{\"title\":\" \",\"body\":\"B\"}");
        invalid("{\"title\":\"A\\nB\",\"body\":\"B\"}");
        invalid("{\"title\":\"A\",\"body\":\"A\\u202eB\"}");
        invalid("{\"title\":\"A\",\"body\":\"A\\u0000B\"}");
        invalid("{\"title\":\"A\",\"body\":\"A\\ud800B\"}");
    }
}
