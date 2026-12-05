package local.androidvpnbridge.agent;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.Service;
import android.content.Intent;
import android.net.ConnectivityManager;
import android.net.LinkProperties;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.RouteInfo;
import android.os.IBinder;
import android.util.Log;

import java.io.IOException;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.util.HashSet;
import java.util.Objects;
import java.util.Set;

public final class ProxyService extends Service {
    private ConnectivityManager connectivity;
    private HttpProxy proxy;
    private ConnectivityManager.NetworkCallback callback;
    private Network observedVpn;
    private Set<RouteInfo> observedRoutes = new HashSet<>();

    @Override public void onCreate() {
        super.onCreate();
        NotificationManager notifications = getSystemService(NotificationManager.class);
        notifications.createNotificationChannel(new NotificationChannel(
            "bridge", "Android VPN Bridge", NotificationManager.IMPORTANCE_LOW));
        startForeground(1, new Notification.Builder(this, "bridge")
            .setContentTitle("Android VPN Bridge")
            .setContentText("Listening on the emulator loopback interface")
            .setSmallIcon(android.R.drawable.stat_sys_upload)
            .setOngoing(true).build());

        connectivity = getSystemService(ConnectivityManager.class);
        try {
            proxy = new HttpProxy(new HttpProxy.Upstream() {
                @Override public boolean available() { return activeVpn() != null; }
                @Override public long memoryKiB() { return android.os.Debug.getPss(); }
                @Override public Socket connect(String host, int port) throws IOException {
                    return connectThroughVpn(host, port);
                }
            });
            proxy.start();
            HttpProxy current = proxy;
            ConnectivityManager.NetworkCallback listener = new ConnectivityManager.NetworkCallback() {
                @Override public void onAvailable(Network network) { updateVpnRoutes(current); }
                @Override public void onLost(Network network) { updateVpnRoutes(current); }
                @Override public void onCapabilitiesChanged(Network network, NetworkCapabilities capabilities) {
                    updateVpnRoutes(current);
                }
                @Override public void onLinkPropertiesChanged(Network network, LinkProperties properties) {
                    updateVpnRoutes(current);
                }
            };
            connectivity.registerDefaultNetworkCallback(listener);
            callback = listener;
            updateVpnRoutes(current);
        } catch (IOException | RuntimeException failure) {
            Log.e("AndroidVpnBridge", "Cannot start local proxy", failure);
            stopSelf();
        }
    }

    @Override public int onStartCommand(Intent intent, int flags, int startId) {
        return START_NOT_STICKY;
    }

    @Override public IBinder onBind(Intent intent) { return null; }

    @Override public void onDestroy() {
        if (callback != null) connectivity.unregisterNetworkCallback(callback);
        if (proxy != null) proxy.close();
        super.onDestroy();
    }

    private synchronized void updateVpnRoutes(HttpProxy current) {
        Network vpn = activeVpn();
        LinkProperties properties = vpn == null ? null : connectivity.getLinkProperties(vpn);
        Set<RouteInfo> routes = properties == null ? new HashSet<>() : new HashSet<>(properties.getRoutes());
        if (!Objects.equals(vpn, observedVpn) || !routes.equals(observedRoutes)) {
            observedVpn = vpn;
            observedRoutes = routes;
            current.closeConnections();
        }
    }

    private Network activeVpn() {
        Network network = connectivity.getActiveNetwork();
        if (network == null) return null;
        NetworkCapabilities capabilities = connectivity.getNetworkCapabilities(network);
        return capabilities != null && capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
            ? network : null;
    }

    private Socket connectThroughVpn(String host, int port) throws IOException {
        Network network = activeVpn();
        if (network == null) throw new IOException("VPN unavailable for the Android proxy");
        LinkProperties links = connectivity.getLinkProperties(network);
        if (links == null) throw new IOException("VPN routes unavailable");

        IOException error = new IOException("Destination is outside the VPN routes");
        for (InetAddress address : network.getAllByName(host)) {
            if (!hasRoute(links, address)) continue;
            Socket socket = network.getSocketFactory().createSocket();
            try {
                socket.connect(new InetSocketAddress(address, port), 8_000);
                if (!network.equals(activeVpn())) throw new IOException("VPN changed");
                return socket;
            } catch (IOException failure) {
                socket.close();
                error = failure;
            }
        }
        throw error;
    }

    private static boolean hasRoute(LinkProperties links, InetAddress address) {
        RouteInfo best = null;
        for (RouteInfo route : links.getRoutes()) {
            if (route.matches(address) && (best == null || route.getDestination().getPrefixLength()
                > best.getDestination().getPrefixLength())) best = route;
        }
        return best != null && (android.os.Build.VERSION.SDK_INT < 33
            || best.getType() == RouteInfo.RTN_UNICAST);
    }
}
