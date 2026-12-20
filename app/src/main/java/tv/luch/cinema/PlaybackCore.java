package tv.luch.cinema;

import java.nio.charset.StandardCharsets;
import org.json.JSONException;
import org.json.JSONObject;

/** In-process Rust decisions, request coordination and caching. Neither the UI nor the history timer launches a process. */
final class PlaybackCore {
    static { System.loadLibrary("vesper_playback"); }

    private PlaybackCore() {}
    static native void storePoster(byte[] metadata,byte[] image);
    private static native byte[] decide(byte[] input);

    static JSONObject fields(Object... pairs) {
        if ((pairs.length & 1) != 0) throw new IllegalArgumentException("Expected name/value pairs");
        JSONObject object = new JSONObject();
        try {
            for (int i = 0; i < pairs.length; i += 2)
                object.put((String)pairs[i], pairs[i + 1]);
            return object;
        } catch (JSONException e) {
            throw new IllegalArgumentException(e);
        }
    }

    static JSONObject call(String op, Object... pairs) {
        try {
            JSONObject request = fields(pairs).put("op", op);
            byte[] result = decide(request.toString().getBytes(StandardCharsets.UTF_8));
            if (result == null) throw new IllegalArgumentException("Invalid playback request " + op);
            return new JSONObject(new String(result, StandardCharsets.UTF_8));
        } catch (JSONException e) {
            throw new IllegalStateException("Invalid playback response " + op, e);
        }
    }
}
