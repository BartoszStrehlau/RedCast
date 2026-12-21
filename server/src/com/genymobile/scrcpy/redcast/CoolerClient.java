package com.genymobile.scrcpy.redcast;

import android.os.Binder;
import android.os.Bundle;
import android.os.IBinder;
import android.os.Parcel;

import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;

/**
 * Hand-written client for cn.nubia.neodevice.sdk.INeoDeviceSdkService (cn.nubia.externdevice), layout from EXTERNDEVICE.md section 2,
 * verified against the service's Stub (externdevice src cn\nubia\neodevice\sdk\b.java, onTransact case 6 at line 283-287 and Proxy
 * setDeviceProperty at line 201-216).
 * <p>
 * setDeviceProperty (code 6) is reachable ONLY through {@link #setPower}, {@link #setSmartTemperatureControl} and {@link #setCoolingLevel}:
 * the property name is a literal in each of them, so no other property (destroyerMode, light/RGB, ...) can be sent. Callers: the module's
 * cooler keeper and restore ({@link Cooler}) and the probe's opt-in --cooler-set. Codes 1/2/4/5/7 can make the cooler app auto-connect a
 * matched cooler; the default probe uses code 3 only.
 */
public final class CoolerClient {

    public static final String DESCRIPTOR = "cn.nubia.neodevice.sdk.INeoDeviceSdkService";
    public static final String CALLBACK_DESCRIPTOR = "cn.nubia.neodevice.sdk.INeoDeviceSdkCallback";

    public static final String ACTION_SDK_SERVICE = "cn.nubia.neodevice.sdk.ACTION_SDK_SERVICE";
    public static final String PACKAGE = "cn.nubia.externdevice";
    public static final String SERVICE_CLASS = "cn.nubia.neodevice.sdk.NeoDeviceSdkService";

    // service transaction codes (FIRST_CALL_TRANSACTION + n)
    public static final int TRANSACTION_registerCallback = 1;
    public static final int TRANSACTION_unregisterCallback = 2;
    public static final int TRANSACTION_getSdkVersion = 3;
    public static final int TRANSACTION_getConnectedDevices = 4;
    public static final int TRANSACTION_hasDeviceConnected = 5;
    /** boolean setDeviceProperty(String mac, String prop, Bundle value): mutating, see the class comment */
    public static final int TRANSACTION_setDeviceProperty = 6;
    public static final int TRANSACTION_getDeviceProperty = 7;

    // callback codes
    public static final int CB_onDeviceConnected = 1;
    public static final int CB_onDeviceDisconnected = 2;
    public static final int CB_onConnectionFailed = 3;
    public static final int CB_onDeviceStateChanged = 4;
    public static final int CB_onServiceConnected = 5;
    public static final int CB_onConnectedDevicesResult = 6;
    public static final int CB_onDevicePropertyChanged = 7;
    public static final int CB_onDeviceCapabilitiesResult = 8;

    private final IBinder remote;

    public CoolerClient(IBinder remote) {
        this.remote = remote;
    }

    public String getInterfaceDescriptor() throws Exception {
        return remote.getInterfaceDescriptor();
    }

    public String getSdkVersion() throws Exception {
        Parcel data = Parcel.obtain();
        Parcel reply = Parcel.obtain();
        try {
            data.writeInterfaceToken(DESCRIPTOR);
            remote.transact(TRANSACTION_getSdkVersion, data, reply, 0);
            reply.readException();
            return reply.readString();
        } finally {
            reply.recycle();
            data.recycle();
        }
    }

    public boolean hasDeviceConnected(String type) throws Exception {
        Parcel data = Parcel.obtain();
        Parcel reply = Parcel.obtain();
        try {
            data.writeInterfaceToken(DESCRIPTOR);
            data.writeString(type);
            remote.transact(TRANSACTION_hasDeviceConnected, data, reply, 0);
            reply.readException();
            return reply.readInt() != 0;
        } finally {
            reply.recycle();
            data.recycle();
        }
    }

    /** Result arrives through the registered callback (code 6). */
    public void getConnectedDevices(String type) throws Exception {
        Parcel data = Parcel.obtain();
        Parcel reply = Parcel.obtain();
        try {
            data.writeInterfaceToken(DESCRIPTOR);
            data.writeString(type);
            remote.transact(TRANSACTION_getConnectedDevices, data, reply, 0);
            reply.readException();
        } finally {
            reply.recycle();
            data.recycle();
        }
    }

    public Bundle getDeviceProperty(String mac, String prop) throws Exception {
        Parcel data = Parcel.obtain();
        Parcel reply = Parcel.obtain();
        try {
            data.writeInterfaceToken(DESCRIPTOR);
            data.writeString(mac);
            data.writeString(prop);
            remote.transact(TRANSACTION_getDeviceProperty, data, reply, 0);
            reply.readException();
            if (reply.readInt() == 0) {
                return null;
            }
            Bundle b = reply.readBundle();
            if (b != null) {
                b.size(); // unparcel now, while the parcel is valid
            }
            return b;
        } finally {
            reply.recycle();
            data.recycle();
        }
    }

    /** getDeviceProperty, value as 0/1 (Boolean) or the int (Integer); null if the Bundle has no such key or another type. */
    public Integer readProperty(String mac, String prop) throws Exception {
        Bundle b = getDeviceProperty(mac, prop);
        if (b == null || !b.containsKey(prop)) {
            return null;
        }
        Object v = b.get(prop);
        if (v instanceof Boolean) {
            return ((Boolean) v) ? 1 : 0;
        }
        if (v instanceof Integer) {
            return (Integer) v;
        }
        return null;
    }

    // ---- setDeviceProperty (code 6): Bundles built exactly like the game assistant's NeoDeviceController.ActionListener ----

    /** Bundle{"power": boolean} (gameassist NeoDeviceController.java:76-79). */
    public boolean setPower(String mac, boolean on) throws Exception {
        Bundle bundle = new Bundle();
        bundle.putBoolean("power", on);
        return setDeviceProperty(mac, "power", bundle);
    }

    /** Bundle{"smartTemperatureControl": boolean} (gameassist NeoDeviceController.java:68-71). */
    public boolean setSmartTemperatureControl(String mac, boolean on) throws Exception {
        Bundle bundle = new Bundle();
        bundle.putBoolean("smartTemperatureControl", on);
        return setDeviceProperty(mac, "smartTemperatureControl", bundle);
    }

    /** Bundle{"coolingLevel": int} (gameassist NeoDeviceController.java:84-87). */
    public boolean setCoolingLevel(String mac, int level) throws Exception {
        Bundle bundle = new Bundle();
        bundle.putInt("coolingLevel", level);
        return setDeviceProperty(mac, "coolingLevel", bundle);
    }

    /** One of the three setters above, by property. */
    public boolean set(CoolerLogic.Prop p, String mac, int value) throws Exception {
        if (p == CoolerLogic.Prop.POWER) {
            return setPower(mac, value != 0);
        }
        if (p == CoolerLogic.Prop.SMART) {
            return setSmartTemperatureControl(mac, value != 0);
        }
        if (p == CoolerLogic.Prop.LEVEL) {
            return setCoolingLevel(mac, value);
        }
        throw new IllegalArgumentException("not a writable cooler property: " + p);
    }

    /**
     * Parcel layout of the Stub's case 6: interface token, writeString(mac), writeString(prop), writeInt(1) + Bundle.writeToParcel(flags 0)
     * (the Stub reads it with c.c(parcel, Bundle.CREATOR): readInt() != 0 then createFromParcel); reply: readException, readInt() != 0.
     * The boolean is informational only (EXTERNDEVICE.md: the coolingLevel branch returns false after a successful write).
     */
    private boolean setDeviceProperty(String mac, String prop, Bundle value) throws Exception {
        Parcel data = Parcel.obtain();
        Parcel reply = Parcel.obtain();
        try {
            data.writeInterfaceToken(DESCRIPTOR);
            data.writeString(mac);
            data.writeString(prop);
            data.writeInt(1);
            value.writeToParcel(data, 0);
            remote.transact(TRANSACTION_setDeviceProperty, data, reply, 0);
            reply.readException();
            return reply.readInt() != 0;
        } finally {
            reply.recycle();
            data.recycle();
        }
    }

    // ---- binder lookup: IActivityManager.peekService only (never binds, never starts the service) ----

    /** The game assistant's intent form: action + package, no component (EXTERNDEVICE.md section 8 B). */
    public static android.content.Intent sdkIntent() {
        return new android.content.Intent(ACTION_SDK_SERVICE).setPackage(PACKAGE);
    }

    /**
     * IActivityManager.peekService(intent, null, "com.android.shell"): the SDK binder while some other client is bound to the service,
     * else null. The binder is returned only if its interface descriptor is the expected one.
     */
    public static android.os.IBinder peekBinder() throws Exception {
        return peekBinder(null);
    }

    /**
     * As {@link #peekBinder()}, but the interface descriptor is checked only when the binder object differs from known (a binder already
     * checked is not asked again).
     */
    public static android.os.IBinder peekBinder(IBinder known) throws Exception {
        Object am = activityManager();
        java.lang.reflect.Method m = null;
        for (java.lang.reflect.Method c : am.getClass().getMethods()) {
            Class<?>[] p = c.getParameterTypes();
            if ("peekService".equals(c.getName()) && p.length == 3 && p[0] == android.content.Intent.class && p[1] == String.class
                    && p[2] == String.class) {
                m = c;
            }
        }
        if (m == null) {
            throw new NoSuchMethodException("IActivityManager.peekService(Intent, String, String)");
        }
        IBinder b = (IBinder) m.invoke(am, sdkIntent(), null, com.genymobile.scrcpy.FakeContext.PACKAGE_NAME);
        if (b == null) {
            return null;
        }
        if (b == known) {
            return b;
        }
        String d = b.getInterfaceDescriptor();
        if (!DESCRIPTOR.equals(d)) {
            throw new IllegalStateException("peekService returned a binder with descriptor " + d + ", not " + DESCRIPTOR);
        }
        return b;
    }

    private static Object activityManager() throws Exception {
        Class<?> amn = Class.forName("android.app.ActivityManager");
        java.lang.reflect.Method getService = amn.getDeclaredMethod("getService");
        getService.setAccessible(true);
        Object am = getService.invoke(null);
        if (am != null) {
            return am;
        }
        Class<?> cls = Class.forName("android.app.ActivityManagerNative");
        return cls.getDeclaredMethod("getDefault").invoke(null);
    }

    /**
     * registerCallback + getConnectedDevices("") + wait for onConnectedDevicesResult + unregisterCallback (always, also on failure).
     *
     * @return the devices of the result (empty if none), or null if no result arrived within waitMs
     */
    public List<DeviceInfo> connectedDevices(long waitMs) throws Exception {
        Callback cb = new Callback();
        registerCallback(cb);
        try {
            getConnectedDevices("");
            if (!await(cb.devicesResult, waitMs)) {
                if (Thread.currentThread().isInterrupted()) {
                    throw new InterruptedException("interrupted while waiting for onConnectedDevicesResult");
                }
                return null;
            }
            synchronized (cb) {
                return new ArrayList<>(cb.devices);
            }
        } finally {
            unregisterQuietly(cb);
        }
    }

    /** unregisterCallback; on failure one retry; a second failure is logged (the service drops the callback when this process dies). */
    private void unregisterQuietly(Callback cb) {
        try {
            unregisterCallback(cb);
            return;
        } catch (Throwable t) {
            log("[redcast] cooler: unregisterCallback failed, retrying once: " + SystemState.describe(t));
        }
        try {
            unregisterCallback(cb);
        } catch (Throwable t) {
            log("[redcast] cooler: unregisterCallback failed again, callback left registered until this process ends: "
                    + SystemState.describe(t));
        }
    }

    private static void log(String s) {
        try {
            com.genymobile.scrcpy.util.Ln.w(s);
        } catch (Throwable ignored) {
            // nothing
        }
    }

    public void registerCallback(Callback cb) throws Exception {
        callbackCall(TRANSACTION_registerCallback, cb);
    }

    public void unregisterCallback(Callback cb) throws Exception {
        callbackCall(TRANSACTION_unregisterCallback, cb);
    }

    private void callbackCall(int code, Callback cb) throws Exception {
        Parcel data = Parcel.obtain();
        Parcel reply = Parcel.obtain();
        try {
            data.writeInterfaceToken(DESCRIPTOR);
            data.writeStrongBinder(cb);
            remote.transact(code, data, reply, 0);
            reply.readException();
        } finally {
            reply.recycle();
            data.recycle();
        }
    }

    /** One device from onConnectedDevicesResult (NeoDeviceInfo parcel: mac, name, deviceType, extras). */
    public static final class DeviceInfo {
        public final String mac;
        public final String name;
        public final String type;
        public final String extras;
        /** coolingLevel of the extras (Integer), null if absent: the C3 cross-check of a coolingLevel read */
        public final Integer extrasLevel;

        DeviceInfo(String mac, String name, String type, String extras, Integer extrasLevel) {
            this.mac = mac;
            this.name = name;
            this.type = type;
            this.extras = extras;
            this.extrasLevel = extrasLevel;
        }

        @Override
        public String toString() {
            return "mac=" + mac + " name=" + name + " type=" + type + " extras=" + extras;
        }
    }

    /** INeoDeviceSdkCallback implemented directly on Binder (all calls synchronous: answer writeNoException). */
    public static final class Callback extends Binder {
        public final List<String> events = new ArrayList<>();
        public final List<DeviceInfo> devices = new ArrayList<>();
        public final CountDownLatch devicesResult = new CountDownLatch(1);

        public Callback() {
            attachInterface(null, CALLBACK_DESCRIPTOR);
        }

        private synchronized void event(String s) {
            events.add(s);
        }

        @Override
        protected boolean onTransact(int code, Parcel data, Parcel reply, int flags) {
            if (code < FIRST_CALL_TRANSACTION || code > LAST_CALL_TRANSACTION) {
                try {
                    return super.onTransact(code, data, reply, flags);
                } catch (Throwable t) {
                    return false;
                }
            }
            try {
                data.enforceInterface(CALLBACK_DESCRIPTOR);
                switch (code) {
                    case CB_onDeviceConnected:
                        event("onDeviceConnected " + readTypedDevice(data));
                        break;
                    case CB_onDeviceDisconnected: {
                        DeviceInfo d = readTypedDevice(data);
                        event("onDeviceDisconnected " + d + " reason=" + data.readInt());
                        break;
                    }
                    case CB_onConnectionFailed: {
                        DeviceInfo d = readTypedDevice(data);
                        event("onConnectionFailed " + d + " err=" + data.readInt());
                        break;
                    }
                    case CB_onDeviceStateChanged:
                        event("onDeviceStateChanged " + data.readInt());
                        break;
                    case CB_onServiceConnected:
                        event("onServiceConnected " + (data.readInt() != 0));
                        break;
                    case CB_onConnectedDevicesResult: {
                        String type = data.readString();
                        int n = data.readInt();
                        List<DeviceInfo> list = new ArrayList<>();
                        for (int i = 0; i < n; i++) {
                            DeviceInfo d = readTypedDevice(data);
                            if (d != null) {
                                list.add(d);
                            }
                        }
                        synchronized (this) {
                            // one entry per MAC (a result can arrive more than once, and list a device twice)
                            for (DeviceInfo d : list) {
                                boolean dup = false;
                                for (DeviceInfo e : devices) {
                                    dup |= e.mac != null && e.mac.equalsIgnoreCase(d.mac);
                                }
                                if (!dup) {
                                    devices.add(d);
                                }
                            }
                        }
                        event("onConnectedDevicesResult type='" + type + "' count=" + n);
                        devicesResult.countDown();
                        break;
                    }
                    case CB_onDevicePropertyChanged: {
                        String mac = data.readString();
                        String prop = data.readString();
                        event("onDevicePropertyChanged mac=" + mac + " prop=" + prop + " value=" + readTypedBundle(data));
                        break;
                    }
                    case CB_onDeviceCapabilitiesResult: {
                        String mac = data.readString();
                        String type = data.readString();
                        event("onDeviceCapabilitiesResult mac=" + mac + " type=" + type + " value=" + readTypedBundle(data));
                        break;
                    }
                    default:
                        event("unknown callback code " + code + " (" + data.dataSize() + " bytes)");
                        break;
                }
            } catch (Throwable t) {
                event("callback " + code + " parse error: " + SystemState.describe(t));
            }
            if (reply != null && (flags & FLAG_ONEWAY) == 0) {
                reply.writeNoException();
            }
            return true;
        }

        private static DeviceInfo readTypedDevice(Parcel p) {
            if (p.readInt() == 0) {
                return null;
            }
            String mac = p.readString();
            String name = p.readString();
            String type = p.readString();
            Bundle extras = p.readBundle();
            Integer level = null;
            if (extras != null) {
                Object v = extras.get("coolingLevel");
                level = v instanceof Integer ? (Integer) v : null;
            }
            return new DeviceInfo(mac, name, type, bundleToString(extras), level);
        }

        private static String readTypedBundle(Parcel p) {
            if (p.readInt() == 0) {
                return "null";
            }
            return bundleToString(p.readBundle());
        }
    }

    public static String bundleToString(Bundle b) {
        if (b == null) {
            return "null";
        }
        StringBuilder sb = new StringBuilder("{");
        boolean first = true;
        for (String k : b.keySet()) {
            if (!first) {
                sb.append(", ");
            }
            first = false;
            sb.append(k).append('=').append(b.get(k));
        }
        return sb.append('}').toString();
    }

    /** Wait for the latch; on interrupt: stop waiting, restore the interrupt flag, return false. */
    public static boolean await(CountDownLatch latch, long ms) {
        try {
            return latch.await(ms, TimeUnit.MILLISECONDS);
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
            return false;
        }
    }
}
