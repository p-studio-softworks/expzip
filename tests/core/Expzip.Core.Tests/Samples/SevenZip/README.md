# 7z の見本

パスワード付きの 7z を、7-Zip で作った形で確かめるための見本。SharpCompress のテスト用の書庫を写したもの (#365)。

- 出どころ: https://github.com/adamhathcock/sharpcompress の `tests/TestArchives/Archives` (タグ 0.50.8、コミット ef3a923211d6043a3b8d95c96b2808516866efc5)
- ライセンス: SharpCompress と同じ MIT License (Copyright (c) 2014 Adam Hathcock)
- 名前は元のまま。中身は変えていない
- パスワードはどちらも `testpassword`。中身だけを暗号化していて、名前は暗号化していない

回数の極端な値、壊れた書庫、名前まで暗号化した書庫は、テストの中で組み立てて作る (`SevenZipDeflateTests.cs` の `SevenZipBuilder`)。
