package com.remotedesk.agent;

import android.app.Activity;
import android.os.Build;
import android.window.OnBackInvokedCallback;
import android.window.OnBackInvokedDispatcher;

/** Leave root navigation and the higher-priority IME callback to Android. */
final class AndroidBackHandler {
    private final Activity activity;
    private final Runnable action;
    private Api33 registration;

    AndroidBackHandler(Activity activity, Runnable action) {
        this.activity = activity;
        this.action = action;
    }

    void setEnabled(boolean enabled) {
        if (Build.VERSION.SDK_INT < 33) return;
        if (enabled && registration == null) registration = new Api33(activity, action);
        else if (!enabled && registration != null) {
            registration.remove();
            registration = null;
        }
    }

    @androidx.annotation.RequiresApi(33)
    private static final class Api33 {
        final OnBackInvokedDispatcher dispatcher;
        final OnBackInvokedCallback callback;

        Api33(Activity activity, Runnable action) {
            dispatcher = activity.getOnBackInvokedDispatcher();
            callback = action::run;
            dispatcher.registerOnBackInvokedCallback(OnBackInvokedDispatcher.PRIORITY_DEFAULT, callback);
        }

        void remove() { dispatcher.unregisterOnBackInvokedCallback(callback); }
    }
}
