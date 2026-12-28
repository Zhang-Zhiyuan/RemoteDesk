package com.remotedesk.agent;

import android.app.AlertDialog;
import android.content.Context;
import android.content.SharedPreferences;
import android.text.InputType;
import android.widget.RadioButton;
import android.widget.RadioGroup;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import java.util.Locale;

final class AndroidDirectSshDialog {
    static void show(MainActivity activity, MainActivity.RemoteEndpoint source, boolean explicitPort, String key, String deviceId) {
        SharedPreferences prefs = activity.getSharedPreferences("direct_ssh_endpoints", Context.MODE_PRIVATE);
        String device = source == null ? prefs.getString("last", "") : source.host;
        String scope = device.toLowerCase(Locale.ROOT) + "/";
        LinearLayout form = new LinearLayout(activity);
        form.setOrientation(LinearLayout.VERTICAL);
        int pad = AndroidDisplay.dp(activity, 16);
        form.setPadding(pad, pad, pad, pad);
        RadioGroup modes = new RadioGroup(activity);
        String[] labels = { "Windows · 用设备密钥连接", "Linux / 其他 SSH", "WSL · 独立账号" };
        String[] names = { "windows/", "os/", "wsl/" };
        for (int i = 0; i < labels.length; i++) {
            RadioButton button = new RadioButton(activity);
            button.setText(labels[i]); button.setId(android.view.View.generateViewId()); modes.addView(button);
        }
        form.addView(modes);
        EditText host = field(activity, form, "主机 / IP", InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        TextView portTitle = new TextView(activity); form.addView(portTitle);
        EditText port = new EditText(activity); port.setSingleLine(true); port.setInputType(InputType.TYPE_CLASS_NUMBER); form.addView(port);
        TextView hint = new TextView(activity); form.addView(hint);
        String[] hosts = { device, prefs.getString(scope + "os/host", device), prefs.getString(scope + "wsl/host", device) };
        String[] ports = { source != null ? (explicitPort ? String.valueOf(source.port) : "") : prefs.getString(scope + "windows/port", ""),
            prefs.getString(scope + "os/port", "22"), prefs.getString(scope + "wsl/port", "") };
        int initial = prefs.getInt(scope + "mode", prefs.getBoolean(scope + "wsl", false) ? 2 :
            prefs.contains(scope + "os/host") && key.isEmpty() ? 1 : 0);
        if (initial < 0 || initial >= labels.length) initial = 0;
        modes.check(modes.getChildAt(initial).getId());
        int[] selected = { initial };
        Runnable fill = () -> {
            int index = selected[0];
            host.setText(hosts[index]); port.setText(ports[index]);
            portTitle.setText(index == 0 ? "RemoteDesk 端口" : "SSH 端口");
            port.setHint(index == 0 ? "自动探测" : index == 1 ? "22" : "WSL 映射端口");
            port.setContentDescription(portTitle.getText());
            if (index == 0) hint.setText("首次配对需在电脑上确认。SSH 账号和端口会自动获取。");
            else hint.setText(index == 2 ? R.string.ssh_direct_wsl_hint : R.string.ssh_direct_system_hint);
        };
        fill.run();
        modes.setOnCheckedChangeListener((group, id) -> {
            hosts[selected[0]] = host.getText().toString();
            ports[selected[0]] = port.getText().toString();
            selected[0] = group.indexOfChild(group.findViewById(id));
            fill.run();
        });
        ScrollView scroll = new ScrollView(activity); scroll.addView(form);
        AlertDialog dialog = new AlertDialog.Builder(activity).setTitle("SSH / Codex 直连").setView(scroll)
            .setPositiveButton("下一步", null).setNegativeButton("取消", null).create();
        dialog.setOnShowListener(ignored -> dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(v -> {
            try {
                int mode = selected[0];
                String entry = port.getText().toString().trim();
                if (mode == 2 && entry.isEmpty() && host.getText().toString().trim().equalsIgnoreCase(device))
                    throw new IllegalArgumentException("请填写 WSL 对外可达的 SSH 端口。");
                if (!entry.isEmpty() && !entry.matches("[0-9]{1,5}")) throw new IllegalArgumentException("端口必须在 1 到 65535 之间。");
                AndroidDirectSshTarget target = new AndroidDirectSshTarget(host.getText().toString(),
                    entry.isEmpty() ? (mode == 0 ? RemoteDeskProtocol.HOST_PORT : 22) : Integer.parseInt(entry));
                String origin = mode == 0 || device.isEmpty() ? target.host : device;
                String prefix = origin.toLowerCase(Locale.ROOT) + "/";
                String setting = prefix + names[mode];
                if (mode == 0) {
                    boolean same = source != null && target.address().equals(new AndroidDirectSshTarget(source.host, source.port).address());
                    activity.openWindowsPairing(target, entry.isEmpty(), same ? deviceId : "", same ? key : "");
                } else activity.startActivity(AndroidSshTerminalActivity.directIntent(activity, target, mode == 2));
                if (prefs.contains(setting + "host") || prefs.getAll().size() < 250)
                    prefs.edit().putString("last", origin).putInt(prefix + "mode", mode)
                        .putString(setting + "host", target.host).putString(setting + "port", mode == 0 ? entry : String.valueOf(target.port)).apply();
                dialog.dismiss();
            } catch (IllegalArgumentException error) { hint.setText(error.getMessage()); }
        }));
        dialog.show();
    }

    private static EditText field(Context activity, LinearLayout form, String label, int type) {
        TextView title = new TextView(activity); title.setText(label); form.addView(title);
        EditText field = new EditText(activity); field.setSingleLine(true); field.setInputType(type);
        field.setContentDescription(label); form.addView(field);
        return field;
    }
}
