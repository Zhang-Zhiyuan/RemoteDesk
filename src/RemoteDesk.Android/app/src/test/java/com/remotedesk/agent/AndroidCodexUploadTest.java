package com.remotedesk.agent;

import static org.junit.Assert.*;
import java.nio.charset.StandardCharsets;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;
import org.junit.Test;

public class AndroidCodexUploadTest {
    private static final String PNG = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=";
    private static JSONObject image(String url) throws JSONException {
        return new JSONObject().put("type","image").put("url",url);
    }
    private static boolean accepts(JSONObject... parts) throws JSONException {
        JSONObject msg = new JSONObject().put("method","turn/start")
                .put("params",new JSONObject().put("input",new JSONArray(parts)));
        return AndroidCodexUpload.valid(msg, msg.toString().getBytes(StandardCharsets.UTF_8).length);
    }
    @Test public void permitsMultipleInlineImagesButCapsPerImageAndTotalBudget() throws JSONException {
        JSONObject text = new JSONObject().put("type","text").put("text","中文").put("text_elements",new JSONArray());
        String data = "data:image/jpeg;base64,/9j/" + "A".repeat(384 * 1024);
        JSONObject large = image(data);
        assertTrue(accepts(image(PNG)));
        assertTrue(accepts(text, image(PNG), large, large, large));
        assertFalse(accepts(large,large,large,large,image(PNG)));
        assertFalse(accepts(image(data+"A".repeat(64 * 1024))));
        assertFalse(accepts(text.put("text","a".repeat(32001))));
        assertFalse(AndroidCodexUpload.valid(new JSONObject().put("method","thread/start"),262145));
    }
    @Test public void rejectsOffClientPathsAndInvalidRasters() throws JSONException {
        assertFalse(accepts(new JSONObject().put("type","localImage").put("path","/tmp/image.png")));
        assertFalse(accepts(image("https://example.invalid/test.png")));
        assertFalse(accepts(image("data:image/png;base64,SGVsbG8=")));
        assertFalse(accepts(image(PNG+"####")));
        assertFalse(accepts(image(PNG).put("fileId","x")));
    }
}
