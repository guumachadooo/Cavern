# Cavernize Android CI Build Diagnostics (`v2.9.129`)

- **Generated (UTC):** `2026-12-23T15:28:37Z`
- **Commit:** `be673101de86b61f0c3faae8d643031053803345`
- **Build / Run:** `#129` (https://github.com/guumachadooo/Cavern/actions/runs/51367814182)
- **Outcome:** `compile=SUCCESS` · `publish=SUCCESS`
- **Totals:** **0 unique error(s)** · **8 unique warning(s)**

## Layer Status
- **00_Native_NDK**: `SUCCESS` (errors: `0`, warnings: `0`)
- **00b_NativeLibs**: `LOGGED` (errors: `0`, warnings: `0`)
- **01_Cavern**: `PASS` (errors: `0`, warnings: `0`)
- **02_Cavern.Format**: `PASS` (errors: `0`, warnings: `0`)
- **03_Cavernize.Logic**: `PASS` (errors: `0`, warnings: `0`)
- **04_CavernizeAndroid**: `PASS` (errors: `0`, warnings: `8`)
- **05_Shadow_FullApp**: `SKIPPED` (errors: `0`, warnings: `0`)
- **06_Publish_APK**: `SUCCESS` (errors: `0`, warnings: `0`)

## Warning Breakdown by Code
| Code | Count | Priority |
| --- | ---: | --- |
| `CS1570` | 4 | Low |
| `CS1574` | 2 | Low |
| `CA1422` | 1 | High |
| `CA1416` | 1 | High |

## Consolidated Errors
Zero compilation/packaging errors.

## Consolidated Warnings (8 unique)

### 04_CavernizeAndroid (8)
```text
CavernSamples/CavernizeAndroid/Playback/CavernizePlaybackService.cs(14,57): warning CS1570: XML comment has badly formed XML -- 'An identifier was expected.' [CavernSamples/CavernizeAndroid/CavernizeAndroid.csproj]
CavernSamples/CavernizeAndroid/Playback/CavernizePlaybackService.cs(14,57): warning CS1570: XML comment has badly formed XML -- 'The character(s) '-' cannot be used at this location.' [CavernSamples/CavernizeAndroid/CavernizeAndroid.csproj]
CavernSamples/CavernizeAndroid/Playback/CavernizePlaybackService.cs(15,7): warning CS1570: XML comment has badly formed XML -- 'End tag 'summary' does not match the start tag ''.' [CavernSamples/CavernizeAndroid/CavernizeAndroid.csproj]
CavernSamples/CavernizeAndroid/Playback/CavernizePlaybackService.cs(16,1): warning CS1570: XML comment has badly formed XML -- 'Expected an end tag for element 'summary'.' [CavernSamples/CavernizeAndroid/CavernizeAndroid.csproj]
CavernSamples/CavernizeAndroid/Views/FloatingRecorderHostAttachment.cs(19,32): warning CS1574: XML comment has cref attribute 'BadTokenException' that could not be resolved [CavernSamples/CavernizeAndroid/CavernizeAndroid.csproj]
CavernSamples/CavernizeAndroid/Worker/WorkerJobCoordinator.cs(16,70): warning CS1574: XML comment has cref attribute 'IDeathRecipient' that could not be resolved [CavernSamples/CavernizeAndroid/CavernizeAndroid.csproj]
CavernSamples/CavernizeAndroid/MainActivity.cs(166,9): warning CA1422: This call site is reachable on: 'Android' 26.0 and later. 'Activity.OnBackPressed()' is obsoleted on: 'Android' 33.0 and later. (https://learn.microsoft.com/dotnet/fundamentals/code-analysis/quality-rules/ca1422) [CavernSamples/CavernizeAndroid/CavernizeAndroid.csproj]
CavernSamples/CavernizeAndroid/Playback/CavernizePlaybackService.cs(224,28): warning CA1416: This call site is reachable on: 'Android' 29.0 and later. 'ForegroundService.TypeMicrophone' is only supported on: 'android' 30.0 and later. (https://learn.microsoft.com/dotnet/fundamentals/code-analysis/quality-rules/ca1416) [CavernSamples/CavernizeAndroid/CavernizeAndroid.csproj]
```
