package com.amzngod.sdk.iap;

import android.app.Activity;
import android.util.Log;

import com.amazon.cptplugins.AndroidResources;
import com.amazon.cptplugins.CrossPlatformTool;
import com.amazon.cptplugins.concurrent.SdkCallbackListener;
import com.amazon.cptplugins.concurrent.SdkEventListener;
import com.amazon.cptplugins.exceptions.jsonutils.AmazonError;
import com.amazon.device.iap.cpt.AmazonIapV2JavaController;
import com.amazon.device.iap.cpt.AmazonIapV2JavaControllerImpl;
import com.google.gson.Gson;
import com.unity3d.player.UnityPlayer;

/**
 * Pure-Java replacement for libAmazonIapV2Bridge.so + AmazonIapV2JavaControllerNativeProxy.
 *
 * WHY THIS EXISTS
 * The legacy Amazon IAP V2 Unity plugin reaches its Java controller through a JNI relay
 * library that Amazon shipped for 32-bit ABIs only (armeabi, armeabi-v7a, x86). On an arm64
 * build the library cannot be loaded and IAP never initializes. The relay carries no logic:
 * it forwards JSON strings to the controller and pushes responses back with UnitySendMessage.
 * This class does the same without native code, so the module works on every ABI.
 *
 * CONTRACT (mirrors the native bridge, keep in sync with AmazonIapV2UnityAndroid.cs)
 * - init() builds the controller exactly like the legacy proxy did: application context,
 *   event/callback listeners, Android resources, then registerToJavaService().
 * - Every request returns the controller's JSON; an exception becomes the same
 *   {"error": "..."} payload the legacy proxy produced, which the C# side turns into
 *   AmazonException.
 * - Responses are delivered through UnitySendMessage, i.e. on the Unity main thread, to the
 *   GameObject registered with registerCallbackGameObject().
 *
 * This file lives inside the InAppPurchase module folder on purpose: it references Appstore
 * SDK and plugin classes directly and must leave the build together with them when the
 * module is disabled.
 */
public final class AmznGoDIapBridge implements AndroidResources, SdkEventListener, SdkCallbackListener {

    private static final String TAG = "AmznGoDIapBridge";
    private static final String UNITY_EVENT_METHOD = "UnityFireEvent";

    private static final Object LOCK = new Object();
    private static volatile AmazonIapV2JavaController controller;
    private static volatile String callbackGameObject;

    private AmznGoDIapBridge() {
    }

    /** Creates and wires the plugin controller. Safe to call repeatedly. */
    public static void init() {
        if (controller != null) {
            return;
        }

        synchronized (LOCK) {
            if (controller != null) {
                return;
            }

            Activity activity = UnityPlayer.currentActivity;
            if (activity == null) {
                throw new IllegalStateException("UnityPlayer.currentActivity is null");
            }

            AmznGoDIapBridge bridge = new AmznGoDIapBridge();
            AmazonIapV2JavaController created =
                    AmazonIapV2JavaControllerImpl.newInstance(activity.getApplicationContext());
            created.setSdkEventListener(bridge);
            created.setSdkCallbackListener(bridge);
            created.setAndroidResources(bridge);
            created.registerToJavaService();

            controller = created;
        }
    }

    /** Name of the Unity GameObject that receives responses. */
    public static void registerCallbackGameObject(String gameObjectName) {
        callbackGameObject = gameObjectName;
    }

    public static String getUserData(String json) {
        try {
            return requireController().getUserData(json);
        } catch (Exception e) {
            return toErrorJson(e);
        }
    }

    public static String purchase(String json) {
        try {
            return requireController().purchase(json);
        } catch (Exception e) {
            return toErrorJson(e);
        }
    }

    public static String getProductData(String json) {
        try {
            return requireController().getProductData(json);
        } catch (Exception e) {
            return toErrorJson(e);
        }
    }

    public static String getPurchaseUpdates(String json) {
        try {
            return requireController().getPurchaseUpdates(json);
        } catch (Exception e) {
            return toErrorJson(e);
        }
    }

    public static String notifyFulfillment(String json) {
        try {
            return requireController().notifyFulfillment(json);
        } catch (Exception e) {
            return toErrorJson(e);
        }
    }

    public static String verifyLicense(String json) {
        try {
            return requireController().verifyLicense(json);
        } catch (Exception e) {
            return toErrorJson(e);
        }
    }

    public static String getAppstoreSDKMode(String json) {
        try {
            return requireController().getAppstoreSDKMode(json);
        } catch (Exception e) {
            return toErrorJson(e);
        }
    }

    @Override
    public void fireSdkEvent(String json) {
        sendToUnity(UNITY_EVENT_METHOD, json);
    }

    /**
     * Per-call callbacks are not part of the IAP plugin: every response arrives as an event
     * (fireSdkEvent). Nothing in AmazonIapV2Client / AmazonIapV2JavaService invokes this, and
     * the C# side has no receiver for it, so forwarding would only produce a failed
     * UnitySendMessage. Logged instead, to make an unexpected invocation visible.
     */
    @Override
    public void handleSdkCallback(String json) {
        Log.w(TAG, "Unexpected SDK callback ignored (IAP responses are delivered as events)");
    }

    @Override
    public Activity getCurrentAndroidActivity() {
        return UnityPlayer.currentActivity;
    }

    @Override
    public CrossPlatformTool getCrossPlatformTool() {
        return CrossPlatformTool.UNITY;
    }

    private static AmazonIapV2JavaController requireController() {
        AmazonIapV2JavaController current = controller;
        if (current == null) {
            throw new IllegalStateException("AmznGoDIapBridge.init() has not completed");
        }
        return current;
    }

    private static String toErrorJson(Exception e) {
        return new Gson().toJson(new AmazonError(e));
    }

    private static void sendToUnity(String method, String json) {
        String target = callbackGameObject;
        if (target == null) {
            Log.w(TAG, "No callback GameObject registered, dropping " + method);
            return;
        }
        UnityPlayer.UnitySendMessage(target, method, json == null ? "" : json);
    }
}
