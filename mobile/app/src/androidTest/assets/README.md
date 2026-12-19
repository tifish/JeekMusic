# Synthetic native-tag fixtures

No personal music or downloaded lyrics are included.

- `corpus/`: verbatim shared corpus from commit `167d97ef4e43df2ce2ed110fe2e3a737dbef33dd`, `testdata/tag-writing/`. `SOURCE.json` pins that commit and manifest SHA. The copied README/generator describe its FFmpeg silence/procedural images and short synthetic tone.
- `boundaries/`: generated from that corpus by `mobile/tools/generate_tag_boundary_fixtures.py`. Native private/unknown metadata, Unicode image descriptions, multiple/empty values, dates, ambiguous SYLT, Opus binary extensions, chained Ogg, fast-start padding, finite CHAP/CTOC file positions, protected CENC/saio, and 70,000-character Vorbis/Opus lyrics. The synthetic CENC key is 16 zero bytes (not a credential); its FFmpeg baseline uses that fixed key. The manifest records every exact asset SHA; generation independently decodes every output with FFmpeg. All writes stay under this assets directory.
- `review-boundaries/`: deterministic `generate_tag_review_fixtures.py` assets for the `7c439e2` review: real `iloc` file references and unclassified UUIDs at three structural metadata levels, v2.3/v2.4 unknown frames declaring tag-alter invalidation, plus an opaque leaf containing fake atom names that must remain writable. These formats are independently checked with raw offsets/flags and FFmpeg in the review acceptance. `boundaries/private.m4a` now safely refuses because its movie UUID has no classified relocation semantics; typed private/unknown items remain covered by the shared corpus and `safe-opaque.m4a`.
- `tag-writer-tone.mp3`: 0.25 s, 440 Hz, 44.1 kHz mono MPEG audio, no tags; generated with FFmpeg `-f lavfi -i sine=frequency=440:sample_rate=44100 -t 0.25 -c:a libmp3lame -b:a 128k -map_metadata -1 -write_xing 0 -id3v2_version 0`.
- `native-unicode.flac/m4a/ogg`: short FFmpeg-generated 440 Hz tone with explicitly UTF-8 title `花火? Café Ελληνικά العربية 𠮷😀`, artist `周深 · Björk`, album `合成专辑 𠮷😀`, comment `保留备注?` and synthetic timed lyric `[00:00.00]原有合成歌词? 𠮷😀`. They supplement the shared silent corpus with nonzero Android PCM comparisons.
- `native-unicode.wav`: hand-framed RIFF PCM + an ID3v2.4 chunk, with the final PCM bytes beginning `TAG`. FFmpeg decodes it, but API35 MediaExtractor rejects the original before editing. The test therefore asserts exact refusal/fallback and uses host FFmpeg PCM; it does not claim Android decoding passed for this file.

The literal question marks are intentional. Writers must retain them. Lyrics are short original test strings, including bilingual synthetic lines, empty lines, offsets, CRLF and millisecond timestamps. Tests never read user songs or contact online lyrics/cover services.

See `docs/tag-writing-policy.md` for the shared cross-platform tag-writing contract and platform capability boundaries.

- `analysis-long-tone.ogg`: 40s synthetic 440Hz/44100Hz stereo Vorbis, generated with FFmpeg `-f lavfi -i sine=frequency=440:sample_rate=44100:duration=40 -ac 2 -c:a libvorbis -q:a 2 -map_metadata -1`. Long fractional seek regression for analysis preroll; SHA256 `63a409f932103d4a125395b8718f2d88109474fff25eddb178bbe664d3d6cd6a`. No copyrighted recording.
