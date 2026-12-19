#include "PlaybackCore.h"
#include <jni.h>
#include <string.h>

// Use byte arrays on both sides. JNI's modified UTF-8 cannot represent all
// titles and studio names in the same encoding as serde_json.
JNIEXPORT jbyteArray JNICALL
Java_tv_luch_cinema_PlaybackCore_decide(JNIEnv *env, jclass type, jbyteArray input) {
    (void)type;
    jsize size = (*env)->GetArrayLength(env, input);
    jbyte *data = (*env)->GetByteArrayElements(env, input, NULL);
    if (!data) return NULL;
    char *reply = vesper_decide((const uint8_t *)data, (size_t)size);
    (*env)->ReleaseByteArrayElements(env, input, data, JNI_ABORT);
    if (!reply) return NULL;
    size_t length = strlen(reply);
    jbyteArray result = NULL;
    if (length <= INT32_MAX) {
        result = (*env)->NewByteArray(env, (jsize)length);
        if (result)
            (*env)->SetByteArrayRegion(env, result, 0, (jsize)length, (const jbyte *)reply);
    }
    vesper_release(reply);
    return result;
}
