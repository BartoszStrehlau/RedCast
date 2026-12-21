package com.genymobile.scrcpy.redcast;

import com.genymobile.scrcpy.FakeContext;

import android.content.ComponentName;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.content.pm.ResolveInfo;

import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.util.ArrayList;
import java.util.Collections;
import java.util.HashSet;
import java.util.List;
import java.util.Set;

/**
 * Read-only lookups for the performance-mode feature: the tasks on scrcpy's virtual display (hidden IActivityTaskManager, by reflection)
 * and the launcher components (HOME / SECONDARY_HOME intent set). Called on the module thread only. Never writes anything.
 */
final class PerfTasks {

    private static final String CATEGORY_SECONDARY_HOME = "android.intent.category.SECONDARY_HOME";
    /** Home set re-queried at most this often (a failed query is retried at the same pace). */
    private static final long HOME_REFRESH_MS = 60000;

    private static Object service;
    private static Method rootTasksOnDisplay;
    private static Method getTasks4;
    private static Method getTasks1;
    private static String route = "none";

    private static Set<String> home = Collections.emptySet();
    private static long homeAt;
    private static boolean homeOk;

    private PerfTasks() {
    }

    static String route() {
        return route;
    }

    private static Object service() throws ReflectiveOperationException {
        if (service == null) {
            // android.app.ActivityTaskManager.getService() (hidden, API 29+): IActivityTaskManager
            Class<?> atm = Class.forName("android.app.ActivityTaskManager");
            service = atm.getMethod("getService").invoke(null);
            if (service == null) {
                throw new IllegalStateException("ActivityTaskManager.getService() returned null");
            }
            for (Method m : service.getClass().getMethods()) {
                Class<?>[] p = m.getParameterTypes();
                if ("getAllRootTaskInfosOnDisplay".equals(m.getName()) && p.length == 1 && p[0] == int.class) {
                    rootTasksOnDisplay = m;
                } else if ("getTasks".equals(m.getName()) && p.length == 4 && p[0] == int.class && p[1] == boolean.class
                        && p[2] == boolean.class && p[3] == int.class) {
                    getTasks4 = m;
                } else if ("getTasks".equals(m.getName()) && p.length == 1 && p[0] == int.class) {
                    getTasks1 = m;
                }
            }
        }
        return service;
    }

    /**
     * Root tasks on the display, top-most first. Route 1: getAllRootTaskInfosOnDisplay(displayId) (API 31+, MANAGE_ACTIVITY_TASKS, which
     * the shell uid holds; list built top to bottom by RootWindowContainer). Fallback: getTasks(...) filtered by TaskInfo.displayId
     * (running tasks, most recent first).
     */
    static List<PerfLogic.TaskRec> tasksOnDisplay(int displayId) throws ReflectiveOperationException {
        Object s = service();
        List<?> infos;
        boolean filter;
        infos = null;
        filter = true;
        if (rootTasksOnDisplay != null) {
            try {
                infos = (List<?>) rootTasksOnDisplay.invoke(s, displayId);
                filter = false;
                route = "getAllRootTaskInfosOnDisplay";
            } catch (java.lang.reflect.InvocationTargetException e) {
                if (!(e.getCause() instanceof SecurityException) || (getTasks4 == null && getTasks1 == null)) {
                    throw e;
                }
                rootTasksOnDisplay = null; // refused for this uid: use getTasks from now on
            }
        }
        if (!filter) {
            // got the root tasks
        } else if (getTasks4 != null) {
            infos = (List<?>) getTasks4.invoke(s, 20, false, false, displayId);
            filter = true;
            route = "getTasks(4)";
        } else if (getTasks1 != null) {
            infos = (List<?>) getTasks1.invoke(s, 20);
            filter = true;
            route = "getTasks(1)";
        } else {
            throw new NoSuchMethodException("IActivityTaskManager: no getAllRootTaskInfosOnDisplay / getTasks");
        }
        List<PerfLogic.TaskRec> out = new ArrayList<>();
        if (infos == null) {
            return out;
        }
        for (Object info : infos) {
            if (info == null) {
                continue;
            }
            if (filter) {
                Integer d = intField(info, "displayId");
                if (d == null || d != displayId) {
                    continue;
                }
            }
            Object top = field(info, "topActivity");
            if (!(top instanceof ComponentName)) {
                continue;
            }
            ComponentName cn = (ComponentName) top;
            Boolean visible = boolField(info, "visible"); // RootTaskInfo
            if (visible == null) {
                visible = boolField(info, "isVisible"); // TaskInfo (API 31+)
            }
            Integer type = intField(info, "topActivityType");
            out.add(new PerfLogic.TaskRec(cn.getPackageName(), cn.getClassName(), visible, type == null ? -1 : type));
        }
        return out;
    }

    /** Components of the HOME and SECONDARY_HOME activities (cached, re-queried every minute). Never throws. */
    static Set<String> homeComponents(long now) {
        if (homeAt != 0 && now - homeAt < HOME_REFRESH_MS) {
            return home;
        }
        homeAt = now;
        try {
            PackageManager pm = FakeContext.get().getPackageManager();
            Set<String> s = new HashSet<>();
            for (String cat : new String[] {Intent.CATEGORY_HOME, CATEGORY_SECONDARY_HOME}) {
                Intent i = new Intent(Intent.ACTION_MAIN);
                i.addCategory(cat);
                List<ResolveInfo> l = pm.queryIntentActivities(i, PackageManager.MATCH_DISABLED_COMPONENTS);
                if (l == null) {
                    continue;
                }
                for (ResolveInfo r : l) {
                    if (r != null && r.activityInfo != null) {
                        s.add(r.activityInfo.packageName + "/" + r.activityInfo.name);
                    }
                }
            }
            home = Collections.unmodifiableSet(s);
            homeOk = true;
        } catch (Throwable t) {
            homeOk = false; // activity type and the SecondaryDisplayLauncher rule still apply
        }
        return home;
    }

    static boolean homeOk() {
        return homeOk;
    }

    private static Object field(Object o, String name) {
        Class<?> c = o.getClass();
        while (c != null) {
            try {
                Field f = c.getDeclaredField(name);
                f.setAccessible(true);
                return f.get(o);
            } catch (NoSuchFieldException e) {
                c = c.getSuperclass();
            } catch (Throwable t) {
                return null;
            }
        }
        return null;
    }

    private static Integer intField(Object o, String name) {
        Object v = field(o, name);
        return v instanceof Integer ? (Integer) v : null;
    }

    private static Boolean boolField(Object o, String name) {
        Object v = field(o, name);
        return v instanceof Boolean ? (Boolean) v : null;
    }
}
