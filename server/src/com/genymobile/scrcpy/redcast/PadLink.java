package com.genymobile.scrcpy.redcast;

import com.genymobile.scrcpy.wrappers.ServiceManager;

import android.os.IBinder;

import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Method;

/**
 * Hidden input-manager association by input device DESCRIPTOR:
 * {@code addUniqueIdAssociationByDescriptor(String descriptor, String displayUniqueId)} and
 * {@code removeUniqueIdAssociationByDescriptor(String descriptor)}.
 * <p>
 * Server side seen in the phone's InputManagerService (same permission check as the by-port variant that upstream scrcpy uses). The client
 * method is looked up by reflection, first on the android.hardware.input.InputManager object that upstream's InputManager wrapper holds,
 * then on the IInputManager binder interface. Nothing is cached when the lookup fails, so a later call retries.
 */
final class PadLink {

    private static final String ADD = "addUniqueIdAssociationByDescriptor";
    private static final String REMOVE = "removeUniqueIdAssociationByDescriptor";

    private static Object target;
    private static Method addMethod;
    private static Method removeMethod;
    private static String route = "?";

    private PadLink() {
    }

    static synchronized String route() {
        return route;
    }

    private static synchronized void init() throws Exception {
        if (target != null) {
            return;
        }
        StringBuilder err = new StringBuilder();
        // 1. the android.hardware.input.InputManager held by upstream's wrapper (field "manager")
        try {
            Object im = SystemState.binderOf(ServiceManager.getInputManager());
            Method a = im.getClass().getMethod(ADD, String.class, String.class);
            Method r = im.getClass().getMethod(REMOVE, String.class);
            set(im, a, r, "android.hardware.input.InputManager");
            return;
        } catch (Throwable t) {
            err.append("InputManager: ").append(SystemState.describe(t));
        }
        // 2. the IInputManager binder interface
        try {
            Object iim = inputManagerInterface();
            Method a = iim.getClass().getMethod(ADD, String.class, String.class);
            Method r = iim.getClass().getMethod(REMOVE, String.class);
            set(iim, a, r, "IInputManager");
            return;
        } catch (Throwable t) {
            err.append("; IInputManager: ").append(SystemState.describe(t));
        }
        throw new NoSuchMethodException(ADD + "/" + REMOVE + " not available: " + err);
    }

    private static void set(Object t, Method a, Method r, String how) {
        target = t;
        addMethod = a;
        removeMethod = r;
        route = how + "." + ADD + "(String, String)";
    }

    /** IInputManager via android.os.ServiceManager.getService("input"). */
    static Object inputManagerInterface() throws Exception {
        Method getService = Class.forName("android.os.ServiceManager").getDeclaredMethod("getService", String.class);
        IBinder binder = (IBinder) getService.invoke(null, "input");
        if (binder == null) {
            throw new IllegalStateException("service 'input' not found");
        }
        Method asInterface = Class.forName("android.hardware.input.IInputManager$Stub").getMethod("asInterface", IBinder.class);
        return asInterface.invoke(null, binder);
    }

    static void add(String descriptor, String displayUniqueId) throws Throwable {
        init();
        invoke(addMethod, descriptor, displayUniqueId);
    }

    static void remove(String descriptor) throws Throwable {
        init();
        invoke(removeMethod, descriptor);
    }

    private static void invoke(Method m, Object... args) throws Throwable {
        Object t;
        synchronized (PadLink.class) {
            t = target;
        }
        try {
            m.invoke(t, args);
        } catch (InvocationTargetException e) {
            throw e.getCause() != null ? e.getCause() : e;
        }
    }
}
