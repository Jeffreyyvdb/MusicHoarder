package com.musichoarder.nativeaudio;

import android.appwidget.AppWidgetManager;
import android.appwidget.AppWidgetProvider;
import android.content.ComponentName;
import android.content.Context;
import android.graphics.Bitmap;
import android.os.Build;
import android.os.Bundle;
import android.util.SizeF;
import android.widget.RemoteViews;
import java.util.HashMap;
import java.util.Map;

/** Now Playing: one resizable widget, a 2x2 layout that grows into a 4x2 one with previous and next. */
public class NowPlayingWidgetProvider extends AppWidgetProvider {

    /** Width from which the wide layout fits, in dp. */
    private static final float WIDE_FROM_DP = 250f;

    @Override
    public void onUpdate(Context context, AppWidgetManager manager, int[] ids) {
        renderAsync(context, manager, ids);
    }

    @Override
    public void onAppWidgetOptionsChanged(Context context, AppWidgetManager manager, int id, Bundle options) {
        renderAsync(context, manager, new int[] { id });
    }

    /** Called on {@code mh-widgets-io} by {@link WidgetPublisher}. */
    static void renderAll(Context context) {
        AppWidgetManager manager = AppWidgetManager.getInstance(context);
        int[] ids = manager.getAppWidgetIds(new ComponentName(context, NowPlayingWidgetProvider.class));
        if (ids.length > 0) renderOnIO(context, manager, ids);
    }

    private void renderAsync(Context context, AppWidgetManager manager, int[] ids) {
        Context appContext = context.getApplicationContext();
        PendingResult result = goAsync();
        try {
            WidgetPublisher.get(appContext).executeIO(() -> {
                try {
                    renderOnIO(appContext, manager, ids);
                } finally {
                    if (result != null) result.finish();
                }
            });
        } catch (RuntimeException e) {
            if (result != null) result.finish();
            throw e;
        }
    }

    static void renderOnIO(Context context, AppWidgetManager manager, int[] ids) {
        WidgetPublisher publisher = WidgetPublisher.get(context);
        // A launcher can ask for a redraw in a process nothing is playing in.
        publisher.reconcileOnIO();
        WidgetStore store = publisher.store();
        WidgetSnapshot.NowPlaying now = store.nowPlaying();
        Bitmap cover = now.isNothing() ? null : WidgetViews.cover(store, now.art, WidgetPublisher.ART_PX);
        for (int id : ids) {
            RemoteViews views;
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                Map<SizeF, RemoteViews> sizes = new HashMap<>();
                sizes.put(new SizeF(110f, 110f), WidgetViews.nowPlaying(context, now, cover, false));
                sizes.put(new SizeF(WIDE_FROM_DP, 110f), WidgetViews.nowPlaying(context, now, cover, true));
                views = new RemoteViews(sizes);
            } else {
                int width = manager.getAppWidgetOptions(id).getInt(AppWidgetManager.OPTION_APPWIDGET_MIN_WIDTH, 0);
                views = WidgetViews.nowPlaying(context, now, cover, width >= WIDE_FROM_DP);
            }
            manager.updateAppWidget(id, views);
        }
    }
}
