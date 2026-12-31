package com.remotedesk.agent;

/** A crop in source pixels. Size limits apply after the optional decoder subsampling. */
record AndroidCodexImageRegion(int left, int top, int right, int bottom, int sample) {
    static AndroidCodexImageRegion visible(AndroidViewerViewport view, int previewSample) {
        float scale = view.scale();
        if (previewSample <= 1 || scale * previewSample <= 1f) return null;
        int x = Math.round(view.left()), y = Math.round(view.top());
        int left = Math.max(0, (int)Math.floor(-x / scale));
        int top = Math.max(0, (int)Math.floor(-y / scale));
        int right = Math.min(view.frameWidth, (int)Math.ceil((view.viewWidth - x) / scale));
        int bottom = Math.min(view.frameHeight, (int)Math.ceil((view.viewHeight - y) / scale));
        if (right <= left || bottom <= top) return null;
        for (int sample = 1; sample < previewSample; sample *= 2) {
            // Pick the coarsest level that still supplies a pixel per screen pixel.
            if (scale * sample <= .5f) continue;
            AndroidCodexImageRegion region = new AndroidCodexImageRegion(left,top,right,bottom,sample);
            if (region.fits()) return region;
        }
        return null;
    }

    private boolean fits() {
        int w = (right - left + sample - 1) / sample, h = (bottom - top + sample - 1) / sample;
        return w <= 4096 && h <= 4096 && (long)w * h <= 6L * 1024 * 1024;
    }

    boolean covers(AndroidCodexImageRegion visible) {
        return visible != null && sample <= visible.sample && left <= visible.left && top <= visible.top
            && right >= visible.right && bottom >= visible.bottom;
    }
}
