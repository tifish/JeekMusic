package com.tinyfish.jeekmusic.data.library

import com.tinyfish.jeekmusic.data.db.DirectoryCount
import com.tinyfish.jeekmusic.util.NaturalOrderComparator

data class FolderNode(val name: String, val relativePath: String, val trackCount: Int)

/**
 * 计算目录前缀在 SQLite BINARY 排序下的左闭右开上界（[prefix, upperBound)），
 * 以便直接使用 (folder_id, relative_path) 复合索引做 B-Tree 范围扫描。
 * 返回 null 表示无上界（空串根目录或全 MAX_VALUE）。
 */
object PathPrefixRange {
    fun upperBound(prefix: String): String? {
        if (prefix.isEmpty()) return null
        var i = prefix.lastIndex
        while (i >= 0 && prefix[i] == Char.MAX_VALUE) i--
        if (i < 0) return null
        return prefix.substring(0, i) + (prefix[i].code + 1).toChar()
    }
}

/**
 * 根据歌曲的 relative_path 在内存中折叠出直接子文件夹（docs/design.md §5.2），
 * 不扫描文件系统，所以空文件夹自然不会出现（需求 F-3）。
 */
object FolderTree {

    /** [sortKey] 把文件夹名转成排序键（中文转拼音，需求 U-8）；单元测试里可以不转。 */
    fun children(path: String, counts: List<DirectoryCount>, sortKey: (String) -> String = { it }): List<FolderNode> {
        val byChild = LinkedHashMap<String, Int>()
        for (count in counts) {
            if (!count.relativePath.startsWith(path) || count.relativePath == path) continue
            val childName = count.relativePath.substring(path.length).substringBefore('/')
            if (childName.isEmpty()) continue
            byChild[childName] = (byChild[childName] ?: 0) + count.count
        }
        if (byChild.isEmpty()) return emptyList()
        return byChild.entries
            .map { (name, total) -> FolderNode(name, "$path$name/", total) to sortKey(name) }
            .sortedWith(compareBy(NaturalOrderComparator) { it.second })
            .map { it.first }
    }
}
