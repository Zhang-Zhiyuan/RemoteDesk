package com.remotedesk.agent;

import java.net.Socket;
import java.util.concurrent.Executor;

final class AndroidViewerClosePolicy {
    interface Owner {
        boolean signalClose();

        Socket socket();

        void teardown();
    }

    private AndroidViewerClosePolicy() {
    }

    static boolean close(Owner owner, Executor executor) {
        if (owner == null || !owner.signalClose()) return false;
        // Conscrypt writes TLS close_notify on close(). Only invalidate the
        // owner inline. Wake its blocked reader before joining any workers.
        executor.execute(() -> {
            try {
                AndroidRelay.close(owner.socket());
            } finally {
                owner.teardown();
            }
        });
        return true;
    }
}
