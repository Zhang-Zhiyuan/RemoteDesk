package com.remotedesk.agent;

import static org.junit.Assert.*;
import org.json.JSONException;
import org.json.JSONObject;
import org.junit.Test;

public class AndroidCodexQuotaTest {
    private static final String KEY = "f445392d-851c-4c9e-8c43-cf74f0220953";

    private static JSONObject consume() throws JSONException {
        return new JSONObject().put("id", 4).put("method", "account/rateLimitResetCredit/consume")
                .put("params", new JSONObject().put("idempotencyKey", KEY));
    }

    private static boolean allowed(JSONObject request) throws JSONException {
        return AndroidCodexView.validQuotaRequest(request.toString(), request, request.getJSONObject("params"));
    }

    @Test public void onlyAcknowledgedRequestsAndV4KeysAreAccepted() throws JSONException {
        assertTrue(allowed(consume()));
        JSONObject read = consume().put("method","account/rateLimits/read").put("params", new JSONObject());
        assertTrue(allowed(read));
        read.remove("id");
        assertFalse(allowed(read));
        assertFalse(allowed(consume().put("id", JSONObject.NULL)));
        assertFalse(allowed(consume().put("id", true)));
        assertFalse(allowed(consume().put("id", 0)));
        assertFalse(allowed(consume().put("meta", "unexpected")));
        for (String key : new String[]{"", " ", KEY.replace("-4c", "-1c"), KEY.replace("-8c", "-cc"), KEY + " "})
            assertFalse(allowed(consume().put("params", new JSONObject().put("idempotencyKey", key))));
    }

    @Test public void acceptsOpaqueCreditAndRejectsInvalidAndAmbiguousFields() throws JSONException {
        JSONObject msg = consume(), params = msg.getJSONObject("params");
        params.put("creditId", "a/b:+=\"\\😀");
        assertTrue(allowed(msg));
        params.put("creditId","a".repeat(512));
        assertTrue(allowed(msg));
        for (Object bad : new Object[]{"a".repeat(513), "", "  ", "x\ny", "\ud800", 2, JSONObject.NULL}) {
            params.put("creditId", bad);
            assertFalse(allowed(msg));
        }
        params.put("creditId","ok");
        // Supply the last-value-wins JSONObject a device would create.
        String raw = msg.toString();
        assertFalse(AndroidCodexView.validQuotaRequest(raw.replace("\"id\":", "\"id\":1,\"id\":"), msg, params));
        assertFalse(AndroidCodexView.validQuotaRequest(
                raw.replace("\"creditId\":", "\"creditId\":\"other\",\"creditId\":"), msg, params));
    }
}
