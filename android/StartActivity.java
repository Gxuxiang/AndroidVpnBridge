package local.androidvpnbridge.agent;

import android.app.Activity;
import android.content.Intent;
import android.os.Bundle;

public final class StartActivity extends Activity {
    @Override protected void onCreate(Bundle state) {
        super.onCreate(state);
        startForegroundService(new Intent(this, ProxyService.class));
        finish();
    }
}
