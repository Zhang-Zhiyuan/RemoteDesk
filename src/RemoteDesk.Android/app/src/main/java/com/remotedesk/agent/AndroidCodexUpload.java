package com.remotedesk.agent;

import java.util.Base64;
import java.util.Iterator;
import org.json.JSONArray;
import org.json.JSONObject;

/** Only inline images receive the larger send budget. Paths and URLs are never accepted. */
final class AndroidCodexUpload {
    static final int MAX_CONTROL = 256 * 1024;
    static final int MAX_TURN = 2 * 1024 * 1024;
    private static final int MAX_IMAGE_URL = 448 * 1024;

    private AndroidCodexUpload() { }

    static boolean valid(JSONObject msg, int bytes) {
        if (bytes > MAX_TURN) return false;
        if (!"turn/start".equals(msg.opt("method"))) return bytes <= MAX_CONTROL;
        JSONObject params = msg.optJSONObject("params");
        JSONArray parts = params == null ? null : params.optJSONArray("input");
        if (parts == null || parts.length() > 5) return false;
        int pictures = 0, text = 0;
        for (int i = 0; i < parts.length(); ++i) {
            JSONObject part = parts.optJSONObject(i);
            if (part == null) return false;
            if ("text".equals(part.opt("type"))) {
                if (++text > 1 || !(part.opt("text") instanceof String body) || body.length() > 32000) return false;
                for (Iterator<String> keys = part.keys(); keys.hasNext();) {
                    String key = keys.next();
                    if (!key.equals("text") && !key.equals("type") && !key.equals("text_elements")) return false;
                }
                if (part.has("text_elements") && (part.optJSONArray("text_elements") == null ||
                        part.optJSONArray("text_elements").length() != 0)) return false;
                continue;
            }
            if (++pictures > 4 || !"image".equals(part.opt("type")) || part.length() != 2 ||
                    !(part.opt("url") instanceof String url) || url.length() > MAX_IMAGE_URL) return false;
            boolean png = url.startsWith("data:image/png;base64,");
            if (!png && !url.startsWith("data:image/jpeg;base64,")) return false;
            String payload = url.substring(url.indexOf(',') + 1);
            if (payload.length() % 4 != 0) return false;
            byte[] raw;
            try { raw = Base64.getDecoder().decode(payload); }
            catch (IllegalArgumentException invalid) { return false; }
            int[] signature = png ? new int[]{137,80,78,71,13,10,26,10} : new int[]{255,216,255};
            if (raw.length < signature.length) return false;
            for (int j=0; j<signature.length; ++j) if ((raw[j] & 255) != signature[j]) return false;
            bytes -= url.length();
        }
        return bytes <= MAX_CONTROL;
    }
}
