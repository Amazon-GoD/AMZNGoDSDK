
/* 
* Copyright 2014 Amazon.com,
* Inc. or its affiliates. All Rights Reserved.
*
* Licensed under the Apache License, Version 2.0 (the
* "License"). You may not use this file except in compliance
* with the License. A copy of the License is located at
*
* http://aws.amazon.com/apache2.0/
*
* or in the "license" file accompanying this file. This file is
* distributed on an "AS IS" BASIS, WITHOUT WARRANTIES OR
* CONDITIONS OF ANY KIND, either express or implied. See the
* License for the specific language governing permissions and
* limitations under the License.
*/

#if UNITY_ANDROID
using UnityEngine;
#endif
namespace com.amazon.device.iap.cpt
{
    public abstract partial class AmazonIapV2Impl
    {
#if UNITY_ANDROID
        // Modified by AMZN GoD SDK: the original implementation called libAmazonIapV2Bridge.so
        // through [DllImport]. That library exists for 32-bit ABIs only, so it was replaced by
        // the Java class AmznGoDIapBridge (Plugins/Android/AmznGoDIapBridge.java), which talks
        // to the same plugin controller and works on every ABI. The JSON protocol is unchanged.
        private class AmazonIapV2UnityAndroid : AmazonIapV2UnityBase
        {
            private const string BridgeClassName = "com.amzngod.sdk.iap.AmznGoDIapBridge";

            // Cached JNI class handle. All calls come from the Unity main thread
            // (module code and MonoBehaviour callbacks), which is already attached to the JVM.
            private static AndroidJavaClass bridgeClass;

            private static AndroidJavaClass Bridge
            {
                get
                {
                    if (bridgeClass == null)
                    {
                        bridgeClass = new AndroidJavaClass(BridgeClassName);
                    }

                    return bridgeClass;
                }
            }

            private static void nativeRegisterCallbackGameObject(string name)
            {
                Bridge.CallStatic("registerCallbackGameObject", name);
            }

            private static void nativeInit()
            {
                Bridge.CallStatic("init");
            }

            private static string nativeGetUserDataJson(string jsonMessage)
            {
                return Bridge.CallStatic<string>("getUserData", jsonMessage);
            }

            private static string nativePurchaseJson(string jsonMessage)
            {
                return Bridge.CallStatic<string>("purchase", jsonMessage);
            }

            private static string nativeGetProductDataJson(string jsonMessage)
            {
                return Bridge.CallStatic<string>("getProductData", jsonMessage);
            }

            private static string nativeGetPurchaseUpdatesJson(string jsonMessage)
            {
                return Bridge.CallStatic<string>("getPurchaseUpdates", jsonMessage);
            }

            private static string nativeNotifyFulfillmentJson(string jsonMessage)
            {
                return Bridge.CallStatic<string>("notifyFulfillment", jsonMessage);
            }

            private static string nativeVerifyLicenseJson(string jsonMessage)
            {
                return Bridge.CallStatic<string>("verifyLicense", jsonMessage);
            }

            private static string nativeGetAppstoreSDKModeJson(string jsonMessage)
            {
                return Bridge.CallStatic<string>("getAppstoreSDKMode", jsonMessage);
            }

            public static new AmazonIapV2UnityAndroid Instance
            {
                get
                {
                    return AmazonIapV2UnityBase.getInstance<AmazonIapV2UnityAndroid>();
                }
            }

            protected override void NativeInit()
            {
                AmazonIapV2UnityAndroid.nativeInit();
            }

            protected override void RegisterCallback()
            {
                AmazonIapV2UnityAndroid.nativeRegisterCallbackGameObject(gameObject.name);
            }

            protected override void RegisterEventListener()
            {
                AmazonIapV2UnityAndroid.nativeRegisterCallbackGameObject(gameObject.name);
            }

            protected override void NativeRegisterCrossPlatformTool(string crossPlatformTool)
            {
            }

            protected override string NativeGetUserDataJson(string jsonMessage)
            {
                return AmazonIapV2UnityAndroid.nativeGetUserDataJson(jsonMessage);
            }

            protected override string NativePurchaseJson(string jsonMessage)
            {
                return AmazonIapV2UnityAndroid.nativePurchaseJson(jsonMessage);
            }

            protected override string NativeGetProductDataJson(string jsonMessage)
            {
                return AmazonIapV2UnityAndroid.nativeGetProductDataJson(jsonMessage);
            }

            protected override string NativeGetPurchaseUpdatesJson(string jsonMessage)
            {
                return AmazonIapV2UnityAndroid.nativeGetPurchaseUpdatesJson(jsonMessage);
            }

            protected override string NativeNotifyFulfillmentJson(string jsonMessage)
            {
                return AmazonIapV2UnityAndroid.nativeNotifyFulfillmentJson(jsonMessage);
            }

            protected override string NativeVerifyLicenseJson(string jsonMessage)
            {
                return AmazonIapV2UnityAndroid.nativeVerifyLicenseJson(jsonMessage);
            }

            protected override string NativeGetAppstoreSDKModeJson(string jsonMessage)
            {
                return AmazonIapV2UnityAndroid.nativeGetAppstoreSDKModeJson(jsonMessage);
            }

        }
#endif
    }
}

