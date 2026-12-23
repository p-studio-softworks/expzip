# 7z の見本

パスワード付きの 7z を、7-Zip で作った形で確かめるための見本。SharpCompress のテスト用の書庫を写したもの (#365)。

- 出どころ: https://github.com/adamhathcock/sharpcompress の `tests/TestArchives/Archives` (タグ 0.50.8、コミット ef3a923211d6043a3b8d95c96b2808516866efc5)
- ライセンス: SharpCompress と同じ MIT License (Copyright (c) 2014 Adam Hathcock)
- 名前は元のまま。中身は変えていない
- パスワードはどちらも `testpassword`。中身だけを暗号化していて、名前は暗号化していない

## 名前まで暗号化した書庫 (#539)

`he_` で始まるものは、7-Zip 26.06 (Windows、x64) で `-mhe=on` を付けて作った、名前まで暗号化した書庫。2026-12-23 にテスト用の PC で作った。

| 名前 | 作り方 | パスワード | 見出しの部品の並び |
|---|---|---|---|
| `he_lzma2.7z` | `7z a -t7z -mhe=on -pPass123 he_lzma2.7z *` | `Pass123` | LZMA → AES |
| `he_emptyonly.7z` | `7z a -t7z -mhe=on -pPass123 he_emptyonly.7z empty.txt` | `Pass123` | AES だけ (見出しが小さいので圧縮しない) |
| `he_japanese.7z` | `7z a -t7z -mhe=on -p日本語パス he_japanese.7z a.txt` | `日本語パス` | LZMA → AES |

入れたファイルは次のとおり。`he_lzma2.7z` は全部、`he_emptyonly.7z` は `empty.txt` だけ、`he_japanese.7z` は `a.txt` だけ。

- `a.txt`: `hello 539 ` を 100 回並べ、改行 (CRLF) を付けたもの (1,002 バイト)
- `sub\b.txt`: `second file ` を 200 回並べ、改行 (CRLF) を付けたもの (2,402 バイト)
- `empty.txt`: 0 バイト
- `rand.bin`: 1 から 5,000 までの数をそれぞれ 251 で割った余りを 1 バイトずつ並べたもの (5,000 バイト)

回数の極端な値、壊れた書庫、細工した見出しは、テストの中で組み立てて作る (`SevenZipDeflateTests.cs` の `SevenZipBuilder`)。
