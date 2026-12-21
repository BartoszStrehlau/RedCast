package com.genymobile.scrcpy.redcast;

import com.genymobile.scrcpy.wrappers.ServiceManager;

import java.lang.reflect.Field;
import java.lang.reflect.Method;

/**
 * Real keyguard / interactive state, read through the binders that scrcpy's own wrappers already hold.
 * <p>
 * The upstream wrappers keep their IInterface in a private field named "manager" and expose no keyguard method, so this class reads that
 * field by reflection (no change to the upstream wrappers) and calls the hidden methods by name.
 */
public final class SystemState {

    /** Description of the last method used (for logs / the probe). */
    private static volatile String lastKeyguardMethod = "?";
    private static volatile String lastInteractiveMethod = "?";

    private SystemState() {
        // not instantiable
    }

    static Object binderOf(Object wrapper) throws ReflectiveOperationException {
        Field f = wrapper.getClass().getDeclaredField("manager");
        f.setAccessible(true);
        return f.get(wrapper);
    }

    static Method findNoArg(Object target, String... names) {
        for (String name : names) {
            try {
                return target.getClass().getMethod(name);
            } catch (NoSuchMethodException e) {
                // try next
            }
        }
        return null;
    }

    /**
     * IWindowManager.isKeyguardLocked() (hidden). Returns null if it cannot be determined.
     *
     * @param err if not null, receives the failure description
     */
    public static Boolean isKeyguardLocked(StringBuilder err) {
        try {
            Object wm = binderOf(ServiceManager.getWindowManager());
            Method m = findNoArg(wm, "isKeyguardLocked");
            if (m == null) {
                appendErr(err, "IWindowManager.isKeyguardLocked() not found");
                return null;
            }
            lastKeyguardMethod = "IWindowManager." + m.getName() + "()";
            return (Boolean) m.invoke(wm);
        } catch (Throwable t) {
            appendErr(err, describe(t));
            return null;
        }
    }

    /**
     * IPowerManager.isDisplayInteractive(0) (Android 14+) or isInteractive(). Returns null if it cannot be determined (unlike the upstream
     * wrapper, which returns false on failure).
     */
    public static Boolean isInteractive(StringBuilder err) {
        try {
            Object pm = binderOf(ServiceManager.getPowerManager());
            try {
                Method m = pm.getClass().getMethod("isDisplayInteractive", int.class);
                lastInteractiveMethod = "IPowerManager.isDisplayInteractive(0)";
                return (Boolean) m.invoke(pm, 0);
            } catch (NoSuchMethodException e) {
                Method m = findNoArg(pm, "isInteractive");
                if (m == null) {
                    appendErr(err, "IPowerManager.isInteractive not found");
                    return null;
                }
                lastInteractiveMethod = "IPowerManager.isInteractive()";
                return (Boolean) m.invoke(pm);
            }
        } catch (Throwable t) {
            appendErr(err, describe(t));
            return null;
        }
    }

    public static String keyguardMethod() {
        return lastKeyguardMethod;
    }

    public static String interactiveMethod() {
        return lastInteractiveMethod;
    }

    private static void appendErr(StringBuilder err, String msg) {
        if (err != null) {
            if (err.length() > 0) {
                err.append("; ");
            }
            err.append(msg);
        }
    }

    /** Full class + message, unwrapping InvocationTargetException. */
    public static String describe(Throwable t) {
        Throwable c = t;
        if (c instanceof java.lang.reflect.InvocationTargetException && c.getCause() != null) {
            c = c.getCause();
        }
        return c.getClass().getName() + ": " + c.getMessage();
    }
}
