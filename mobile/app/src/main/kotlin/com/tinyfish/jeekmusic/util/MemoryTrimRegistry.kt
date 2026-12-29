package com.tinyfish.jeekmusic.util

import java.util.concurrent.CopyOnWriteArrayList
import javax.inject.Inject
import javax.inject.Singleton

/**
 * 内存回收回调注册表：各缓存单例在真正被实例化时才注册，
 * 避免 [com.tinyfish.jeekmusic.JeekApp.onTrimMemory] 触发未初始化懒单例的构造。
 */
@Singleton
class MemoryTrimRegistry @Inject constructor() {
    private val listeners = CopyOnWriteArrayList<(Int) -> Unit>()

    fun register(onTrim: (level: Int) -> Unit) {
        listeners += onTrim
    }

    fun dispatch(level: Int) {
        for (listener in listeners) {
            runCatching { listener(level) }
        }
    }
}
