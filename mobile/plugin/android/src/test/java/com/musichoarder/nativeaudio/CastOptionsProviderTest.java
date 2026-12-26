package com.musichoarder.nativeaudio;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;

import com.google.android.gms.cast.CastMediaControlIntent;
import com.google.android.gms.cast.framework.CastOptions;
import org.junit.Test;
import org.junit.runner.RunWith;
import org.robolectric.RobolectricTestRunner;
import org.robolectric.RuntimeEnvironment;

@RunWith(RobolectricTestRunner.class)
public class CastOptionsProviderTest {

    @Test
    public void getCastOptions_usesDefaultMediaReceiver() {
        CastOptionsProvider provider = new CastOptionsProvider();
        CastOptions options = provider.getCastOptions(RuntimeEnvironment.getApplication());
        assertNotNull(options);
        assertEquals(
            CastMediaControlIntent.DEFAULT_MEDIA_RECEIVER_APPLICATION_ID,
            options.getReceiverApplicationId()
        );
        assertNotNull(options.getCastMediaOptions());
        assertNull(provider.getAdditionalSessionProviders(RuntimeEnvironment.getApplication()));
    }

    @Test
    public void openCastRouteSheet_handlesNullActivitySafely() {
        assertFalse(NativeAudioPlugin.openCastRouteSheet(null));
    }
}
