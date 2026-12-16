# Segmented HLS download tests

Tests for `windows/Downloads/Segmented*.cs` (`SegmentedVideo.SaveAsync`). No network access is used: HTTP and DNS are replaced with deterministic fakes, and MPEG-TS remuxing uses the bundled LibVLC from the `VideoLAN.LibVLC.Windows` package already referenced by Vesper.

## Run

From the repository root:

```powershell
../tools/dotnet-win8/dotnet.exe run --project windows-tests/Segmented/SegmentedTests.csproj -c Release
```

Pass a substring to run matching tests only, for example `-- "MPEG-TS"`.

## Fixtures

`fixtures/` contains deterministic 2 second local media (160x90 H.264 baseline video at 15 fps, 48 kHz stereo AAC):

- `ts/seg0.ts`, `ts/seg1.ts`: MPEG-TS HLS segments, one second each.
- `fmp4/init.mp4`, `fmp4/seg0.m4s`, `fmp4/seg1.m4s`: fragmented MP4 init and media segments, one second each.

They were generated once with ffmpeg (`testsrc` + `sine`, libx264 + native aac, HLS muxer with `-hls_time 1`) and checked in as static bytes. The tests never invoke ffmpeg.
