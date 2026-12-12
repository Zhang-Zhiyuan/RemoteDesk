package com.remotedesk.agent;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
import android.content.SharedPreferences;
import android.text.InputType;
import android.widget.CheckBox;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import java.util.Locale;

final class AndroidDirectSshDialog {
    static void show(Activity activity, String source) {
        SharedPreferences prefs = activity.getSharedPreferences("direct_ssh_endpoints", Context.MODE_PRIVATE);
        String device = source.isEmpty() ? prefs.getString("last", "") : source;
        String scope = device.toLowerCase(Locale.ROOT) + "/";
        LinearLayout form = new LinearLayout(activity);
        form.setOrientation(LinearLayout.VERTICAL);
        int pad = AndroidDisplay.dp(activity, 16);
        form.setPadding(pad, pad, pad, pad);
        CheckBox wsl = new CheckBox(activity); wsl.setText(R.string.ssh_wsl_target); form.addView(wsl);
        EditText host = field(activity, form, "SSH 主机 / IP", InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        EditText port = field(activity, form, "SSH 端口", InputType.TYPE_CLASS_NUMBER);
        TextView hint = new TextView(activity); form.addView(hint);
        String[] hosts = { prefs.getString(scope + "os/host", device), prefs.getString(scope + "wsl/host", device) };
        String[] ports = { prefs.getString(scope + "os/port", "22"), prefs.getString(scope + "wsl/port", "") };
        Runnable fill = () -> {
            int index = wsl.isChecked() ? 1 : 0;
            host.setText(hosts[index]);
            port.setText(ports[index]);
            hint.setText(wsl.isChecked() ? R.string.ssh_direct_wsl_hint : R.string.ssh_direct_system_hint);
        };
        wsl.setChecked(prefs.getBoolean(scope + "wsl", false));
        fill.run();
        wsl.setOnCheckedChangeListener((button, checked) -> {
            int previous = checked ? 0 : 1;
            hosts[previous] = host.getText().toString();
            ports[previous] = port.getText().toString();
            fill.run();
        });
        ScrollView scroll = new ScrollView(activity); scroll.addView(form);
        AlertDialog dialog = new AlertDialog.Builder(activity).setTitle("SSH / Codex 直连").setView(scroll)
            .setPositiveButton("下一步", null).setNegativeButton("取消", null).create();
        dialog.setOnShowListener(ignored -> dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(v -> {
            try {
                String entry = port.getText().toString().trim();
                if (wsl.isChecked() && entry.isEmpty() && host.getText().toString().trim().equalsIgnoreCase(device))
                    throw new IllegalArgumentException("请填写 WSL 对外可达的 SSH 端口。");
                if (!entry.isEmpty() && !entry.matches("[0-9]{1,5}")) throw new IllegalArgumentException("SSH 端口必须在 1 到 65535 之间。");
                AndroidDirectSshTarget target = new AndroidDirectSshTarget(host.getText().toString(), entry.isEmpty() ? 22 : Integer.parseInt(entry));
                String origin = device.isEmpty() ? target.host : device;
                String prefix = origin.toLowerCase(Locale.ROOT) + "/";
                String key = prefix + (wsl.isChecked() ? "wsl/" : "os/");
                activity.startActivity(AndroidSshTerminalActivity.directIntent(activity, target, wsl.isChecked()));
                if (prefs.contains(key + "host") || prefs.getAll().size() < 250)
                    prefs.edit().putString("last", origin).putBoolean(prefix + "wsl", wsl.isChecked())
                        .putString(key + "host", target.host).putString(key + "port", String.valueOf(target.port)).apply();
                dialog.dismiss();
            } catch (IllegalArgumentException error) { hint.setText(error.getMessage()); }
        }));
        dialog.show();
    }

    private static EditText field(Activity activity, LinearLayout form, String label, int type) {
        TextView title = new TextView(activity); title.setText(label); form.addView(title);
        EditText field = new EditText(activity); field.setSingleLine(true); field.setInputType(type);
        field.setContentDescription(label); form.addView(field);
        return field;
    }
}
