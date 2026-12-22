# RAR の見本

RAR を作るツールは、ライセンスの都合で Expzip のリポジトリでは使わない。ここの RAR は、SharpCompress のテスト用の書庫を写したもの (#336)。

- 出どころ: https://github.com/adamhathcock/sharpcompress の `tests/TestArchives/Archives` (タグ 0.50.8、コミット ef3a923211d6043a3b8d95c96b2808516866efc5)
- ライセンス: SharpCompress と同じ MIT License (Copyright (c) 2014 Adam Hathcock)
- `Rar.encrypted_filesOnly.rar` だけはタグ 0.50.12 (コミット 6dc071ecdd5ad2ae9a5c562e64260a3d590ce66f) から写した (#365)。パスワードは `test`
- 名前は元のまま。中身は変えていない

攻撃の見本 (辞書の大きさ、見出しの数、リンクなど) は、テストの中で RAR5 の見出しを組み立てて作る (`RarSample.cs`)。
パスワード付きの見本は、RAR5 は `RarSample.cs`、RAR4 は `Rar4Sample.cs` で組み立てる (#365)。
