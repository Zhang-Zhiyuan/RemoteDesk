package com.remotedesk.agent;

import android.content.Context;
import android.view.View;
import android.widget.LinearLayout;
import android.widget.TextView;

/** Resolve compact branding before measuring, so hidden copy occupies no space. */
final class AndroidMainHeaderLayout extends LinearLayout {
    private View mark;
    private TextView title;
    private View subtitle;

    AndroidMainHeaderLayout(Context context) { super(context); }

    void setCompactContent(View mark, TextView title, View subtitle) {
        this.mark = mark;
        this.title = title;
        this.subtitle = subtitle;
        requestLayout();
    }

    @Override protected void onMeasure(int widthMeasureSpec, int heightMeasureSpec) {
        if (mark != null && subtitle != null) {
            int widthDp = Math.round(MeasureSpec.getSize(widthMeasureSpec) /
                getResources().getDisplayMetrics().density);
            boolean compact = AndroidAdaptiveLayout.compactMainHeader(widthDp,
                getResources().getConfiguration().fontScale);
            LayoutParams icon = (LayoutParams) mark.getLayoutParams();
            float required = icon.width + icon.getMarginEnd() + getPaddingLeft() + getPaddingRight()
                + android.text.Layout.getDesiredWidth(title.getText(), title.getPaint());
            mark.setVisibility(required <= MeasureSpec.getSize(widthMeasureSpec) ? VISIBLE : GONE);
            subtitle.setVisibility(compact ? GONE : VISIBLE);
        }
        super.onMeasure(widthMeasureSpec, heightMeasureSpec);
    }
}
