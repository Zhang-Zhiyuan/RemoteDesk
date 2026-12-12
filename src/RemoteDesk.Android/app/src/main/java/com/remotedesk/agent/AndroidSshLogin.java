package com.remotedesk.agent;

/** Login copy follows the chosen operating system, never a guessed hostname or port. */
enum AndroidSshLogin {
    SYSTEM(R.string.ssh_login_system, R.string.ssh_user_system),
    WINDOWS(R.string.ssh_login_windows, R.string.ssh_user_windows),
    WSL(R.string.ssh_login_wsl, R.string.ssh_user_wsl),
    LINUX(R.string.ssh_login_linux, R.string.ssh_user_linux);

    final int guidance, usernameHint;

    AndroidSshLogin(int guidance, int usernameHint) {
        this.guidance = guidance;
        this.usernameHint = usernameHint;
    }

    static AndroidSshLogin target(String platform, boolean wsl) {
        if (wsl) return WSL;
        if ("Windows".equalsIgnoreCase(platform)) return WINDOWS;
        if ("Linux".equalsIgnoreCase(platform)) return LINUX;
        return SYSTEM;
    }

    enum Issue { NONE, USERNAME, PASSWORD, CREDENTIAL_LENGTH, DEVICE_KEY }

    static Issue validate(String username, int secretLength, boolean privateKey, boolean relay, int deviceKeyLength) {
        if (username.length() > 128 || username.trim().isEmpty()) return Issue.USERNAME;
        for (int i = 0; i < username.length(); i++) {
            if (Character.isISOControl(username.charAt(i))) return Issue.USERNAME;
        }
        if (!privateKey && secretLength == 0) return Issue.PASSWORD;
        if (secretLength > 4096) return Issue.CREDENTIAL_LENGTH;
        if (relay && (deviceKeyLength == 0 || deviceKeyLength > 4096)) return Issue.DEVICE_KEY;
        return Issue.NONE;
    }
}
