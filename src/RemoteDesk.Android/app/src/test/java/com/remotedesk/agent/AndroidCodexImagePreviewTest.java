package com.remotedesk.agent;

import static org.junit.Assert.*;
import java.io.IOException;
import org.junit.Test;

public class AndroidCodexImagePreviewTest {
    @Test public void zoomedLargePhotoMapsToOriginalPixelsNotPreviewPixels() {
        AndroidViewerViewport view = new AndroidViewerViewport();
        view.geometry(1080, 1600, 5120, 2880);
        assertNull(AndroidCodexImageRegion.visible(view,2));
        view.originalSize();
        assertEquals(new AndroidCodexImageRegion(2020,640,3100,2240,1), AndroidCodexImageRegion.visible(view,2));
        view.pan(5000,5000);
        assertEquals(new AndroidCodexImageRegion(0,0,1080,1600,1), AndroidCodexImageRegion.visible(view,2));
        view.pan(-5000,-5000);
        assertEquals(new AndroidCodexImageRegion(4040,1280,5120,2880,1), AndroidCodexImageRegion.visible(view,2));
        view.reset();
        assertNull(AndroidCodexImageRegion.visible(view,2));
    }

    @Test public void oddEdgesAndThinImagesStayWithinTheSource() {
        AndroidViewerViewport view = new AndroidViewerViewport();
        view.geometry(400,800,8193,255);
        view.originalSize();
        view.pan(-20000,-20000);
        assertEquals(new AndroidCodexImageRegion(7793,0,8193,255,1), AndroidCodexImageRegion.visible(view,4));
        view.geometry(0,0,8193,255);
        assertNull(AndroidCodexImageRegion.visible(view,4));
    }

    @Test public void oneCropIsReusedOnlyWhenItCoversTheNewViewportAtEnoughResolution() {
        AndroidViewerViewport view = AndroidViewerViewport.forImage();
        view.geometry(720,1280,8192,8192);
        view.originalSize();
        AndroidCodexImageRegion crop = AndroidCodexImageRegion.visible(view,4);
        assertNotNull(crop);
        view.zoomAt(2,360,640);
        assertEquals(2f, view.scale(), .001f);
        AndroidCodexImageRegion zoomed = AndroidCodexImageRegion.visible(view,4);
        assertTrue(crop.covers(zoomed));
        assertFalse(zoomed.covers(crop));
        assertFalse(new AndroidCodexImageRegion(0,0,8192,8192,2).covers(zoomed));
        view.pan(3000,3000);
        assertFalse(crop.covers(AndroidCodexImageRegion.visible(view,4)));
        assertFalse(crop.covers(null));
    }

    @Test public void regionMemoryRemainsBoundedAcrossHighDpiAndLandscapeViewports() {
        AndroidViewerViewport view = new AndroidViewerViewport();
        for (int width : new int[]{540,1080,1920,2560,3840,5120}) {
            view.geometry(width,2160,8192,8192);
            view.reset();
            for (int i=0;i<16;i++) {
                view.zoomAt(1.3f,width/3f,500);
                var crop = AndroidCodexImageRegion.visible(view,4);
                if (crop == null) continue;
                int sample = crop.sample();
                int w = (crop.right()-crop.left()+sample-1)/sample;
                int h = (crop.bottom()-crop.top()+sample-1)/sample;
                assertTrue(w > 0 && h > 0 && w <= 4096 && h <= 4096);
                assertTrue((long)w*h <= 6L*1024*1024);
                assertTrue(crop.right() <= 8192 && crop.bottom() <= 8192);
            }
        }
    }

    @Test public void samplingAllowsExactLimitsAndRoundsOddDimensionsUp() throws IOException {
        assertEquals(1, AndroidCodexImagePreview.sampleSize(4096, 2048));
        assertEquals(2, AndroidCodexImagePreview.sampleSize(4096, 2049));
        assertEquals(2, AndroidCodexImagePreview.sampleSize(8192, 4096));
        assertEquals(4, AndroidCodexImagePreview.sampleSize(1024, 8193));
        assertEquals(4, AndroidCodexImagePreview.sampleSize(8190, 4097));
        assertEquals(4, AndroidCodexImagePreview.sampleSize(16384, 4096));
        assertEquals(4, AndroidCodexImagePreview.sampleSize(8192, 8192));
    }

    @Test public void rejectsInvalidAndOversizedSourcesBeforeDecodingPixels() {
        for (int[] size : new int[][] {{0, 1}, {2, -1}, {16385, 1}, {1, 16385}, {8192, 8193}})
            assertThrows(IOException.class, () -> AndroidCodexImagePreview.sampleSize(size[0], size[1]));
    }

    @Test public void doubleTapKeepsTheTappedPixelThenReturnsToFit() {
        AndroidViewerViewport view = new AndroidViewerViewport();
        view.geometry(400, 300, 1600, 1200);
        int[] pixel = view.point(150, 125, true);
        AndroidCodexImageView.toggleZoom(view, 150, 125);
        assertEquals(1, view.scale(), .0001);
        assertArrayEquals(pixel, view.point(150, 125, true));
        view.pan(-10000, 10000);
        assertEquals(-1200, view.left(), .0001);
        assertEquals(0, view.top(), .0001);
        AndroidCodexImageView.toggleZoom(view, 150, 125);
        assertEquals(.25f, view.scale(), .0001);
        assertEquals(0, view.left(), .0001);
        assertEquals(0, view.top(), .0001);
    }

    @Test public void narrowWindowStillReachesNativePixelsAndClampsAfterRotation() {
        AndroidViewerViewport view = new AndroidViewerViewport();
        view.geometry(320, 180, 4096, 1024);
        AndroidCodexImageView.toggleZoom(view, 160, 90);
        assertEquals(1, view.scale(), .0001);
        view.pan(10000, -10000);
        view.geometry(180, 320, 4096, 1024);
        assertEquals(1, view.scale(), .0001);
        assertTrue(view.left() <= 0 && view.left() + 4096 >= 180);
        assertEquals(-704, view.top(), .0001);
        view.reset();
        view.geometry(320, 180, 4096, 1024);
        assertEquals(320f / 4096, view.scale(), .0001);
    }

    @Test public void smallImagesStayCenteredAtOneToOneEvenAfterDragging() {
        AndroidViewerViewport view = new AndroidViewerViewport();
        view.geometry(600, 480, 200, 120);
        view.originalSize();
        view.pan(200, -180);
        assertEquals(1, view.scale(), .0001);
        assertEquals(200, view.left(), .0001);
        assertEquals(180, view.top(), .0001);
        AndroidCodexImageView.toggleZoom(view, 300, 240);
        assertEquals(3, view.scale(), .0001);
        assertEquals(60, view.top(), .0001);
    }

    @Test public void exactFitCanZoomInAndPinchingCannotEscapeTheLimits() {
        AndroidViewerViewport view = new AndroidViewerViewport();
        view.geometry(400, 300, 400, 300);
        AndroidCodexImageView.toggleZoom(view, 200, 150);
        assertEquals(2, view.scale(), .0001);
        view.zoomAt(1000, 200, 150);
        assertEquals(AndroidViewerViewport.MAX_ZOOM, view.scale(), .0001);
        view.zoomAt(.0001f, 200, 150);
        assertEquals(1, view.scale(), .0001);
        view.geometry(400, 300, 10, 10);
        AndroidCodexImageView.toggleZoom(view, 200, 150);
        assertEquals(1, view.scale(), .0001);
    }
}
