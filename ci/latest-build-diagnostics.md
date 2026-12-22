# Cavernize Android CI Build Diagnostics (`v2.9.128`)

- **Generated (UTC):** `2026-12-22T15:32:25Z`
- **Commit:** `a0f3b8ed99292b15a1891bef635bdce7a34365e0`
- **Build / Run:** `#128` (https://github.com/guumachadooo/Cavern/actions/runs/51095799378)
- **Outcome:** `compile=SUCCESS` · `publish=SUCCESS`
- **Totals:** **0 unique error(s)** · **6 unique warning(s)**

## Layer Status
- **00_Native_NDK**: `SUCCESS` (errors: `0`, warnings: `0`)
- **00b_NativeLibs**: `LOGGED` (errors: `0`, warnings: `0`)
- **01_Cavern**: `PASS` (errors: `0`, warnings: `0`)
- **02_Cavern.Format**: `PASS` (errors: `0`, warnings: `0`)
- **03_Cavernize.Logic**: `PASS` (errors: `0`, warnings: `0`)
- **04_CavernizeAndroid**: `PASS` (errors: `0`, warnings: `6`)
- **05_Shadow_FullApp**: `SKIPPED` (errors: `0`, warnings: `0`)
- **06_Publish_APK**: `SUCCESS` (errors: `0`, warnings: `0`)

## Warning Breakdown by Code
| Code | Count | Priority |
| --- | ---: | --- |
| `CS1570` | 4 | Low |
| `CS1574` | 1 | Low |
| `CA1416` | 1 | High |

## Consolidated Errors
Zero compilation/packaging errors.

## Consolidated Warnings (6 unique)

### 04_CavernizeAndroid (6)
```text
CavernSamples/CavernizeAndroid/Playback/CavernizePlaybackService.cs(14,57): warning CS1570: XML comment has badly formed XML -- 'An identifier was expected.' [CavernSamples/CavernizeAndroid/CavernizeAndroid.csproj]
CavernSamples/CavernizeAndroid/Playback/CavernizePlaybackService.cs(14,57): warning CS1570: XML comment has badly formed XML -- 'The character(s) '-' cannot be used at this location.' [CavernSamples/CavernizeAndroid/CavernizeAndroid.csproj]
CavernSamples/CavernizeAndroid/Playback/CavernizePlaybackService.cs(15,7): warning CS1570: XML comment has badly formed XML -- 'End tag 'summary' does not match the start tag ''.' [CavernSamples/CavernizeAndroid/CavernizeAndroid.csproj]
CavernSamples/CavernizeAndroid/Playback/CavernizePlaybackService.cs(16,1): warning CS1570: XML comment has badly formed XML -- 'Expected an end tag for element 'summary'.' [CavernSamples/CavernizeAndroid/CavernizeAndroid.csproj]
CavernSamples/CavernizeAndroid/Worker/WorkerJobCoordinator.cs(16,70): warning CS1574: XML comment has cref attribute 'IDeathRecipient' that could not be resolved [CavernSamples/CavernizeAndroid/CavernizeAndroid.csproj]
CavernSamples/CavernizeAndroid/Playback/CavernizePlaybackService.cs(224,28): warning CA1416: This call site is reachable on: 'Android' 29.0 and later. 'ForegroundService.TypeMicrophone' is only supported on: 'android' 30.0 and later. (https://learn.microsoft.com/dotnet/fundamentals/code-analysis/quality-rules/ca1416) [CavernSamples/CavernizeAndroid/CavernizeAndroid.csproj]
```
