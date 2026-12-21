# FreezeTag

Tìm (và "đóng băng") nơi trial app trên Windows lưu mốc thời gian của nó.

Windows only. .NET 10.

## Cách dùng

```powershell
dotnet build
dotnet run -- scan    <path\to\app.exe> [--args "..."] [--out report.md] [--json report.json] [--timeout 120] [--no-files] [--no-reg] [--dir <path>]... [--ignore name]...
dotnet run -- freeze  <path\to\app.exe> [--key "HKCU\Software\<Vendor>"]... [--file <path>]... [--args "..."] [--timeout 600] [--no-restore]
dotnet run -- restore <backup-path> [--key "HKCU\Software\<Vendor>"]
dotnet run -- backups [--prune <keep>]
```

### `scan` — tìm "đám mây thời gian"

Chạy app 1 lần, diff registry (`HKCU\Software`) + files (`%APPDATA%`, `%LOCALAPPDATA%`, hoặc các thư mục chỉ định qua `--dir`) trước/sau,
rồi chấm điểm từng change theo độ "giống timestamp":

- `FiletimeLike` — QWord parse được thành FILETIME năm 2000–2100 (+40)
- `TicksLike` — QWord nằm trong dải `.NET DateTime.Ticks` năm 2000–2100 (+40)
- `EpochLike` — DWord/QWord là Unix epoch hợp lệ (giây hoặc mili-giây) (+30/+35)
- `DateTimeString` — string parse được thành ngày tháng (+35)
- `NumericStringTimestamp` — string chứa số Unix epoch / FILETIME / Ticks (+30/+35)
- `BinaryTimestamp` — `REG_BINARY` chứa FILETIME / epoch / Ticks little-endian hoặc ASCII date (+35)
- `NamedLikeTime` / `KeyNewOnFirstRun` / `FileTimestampName` — tên value/key/file chứa time/date/run/trial/licen[sc]e/expire/valid…

Report markdown (kèm gợi ý lệnh `freezetag freeze`) ghi ra file (và tùy chọn `--json`), top 5 in ra console.

### `freeze` — rollback (Registry + Files/Directories)

1. Backup các registry key (`--key`, có thể lặp lại) và file/thư mục (`--file` / `--dir`, có thể lặp lại) vào `%LOCALAPPDATA%\FreezeTag\backups\bundle-...`
2. Chạy app, đợi exit
3. Restore: khôi phục value/kind/file/thư mục về trạng thái ban đầu, xóa các value/subkey/file mới sinh ra (hoặc dùng `restore <backup>` để khôi phục thủ công bất cứ lúc nào).

## Test

```powershell
dotnet test

dotnet run --project ProbeTrial            # app giả lập trial, ghi timestamp vào HKCU\Software\FreezeTagTest
dotnet run -- scan   ProbeTrial\bin\Debug\net10.0\ProbeTrial.exe --no-files
dotnet run -- freeze ProbeTrial\bin\Debug\net10.0\ProbeTrial.exe --key "HKCU\Software\FreezeTagTest"
```

## Đã biết (v1 limitations)

- Không hook đồng hồ (`GetSystemTime`/`RegQueryValueEx`) — chỉ rollback sau exit.
  App kiểm tra expiry *trong lúc chạy* và tự corrupt sẽ cần v2 (wrapper + MinHook).
- Không phát hiện check-online.
- Files xác định thay đổi bằng size+mtime, không hash.
- Registry `scan` chỉ quét `HKCU\Software` (`freeze` hỗ trợ `HKCU\` và `HKLM\` nếu có quyền ghi).


<!-- thanhduykx-authorship -->
## Authorship & Copyright

**Thanh Duy-Steve Author** · [@thanhduykx](https://github.com/thanhduykx)

Attribution and copyright information for original contributions is available in [AUTHORSHIP.md](AUTHORSHIP.md).
