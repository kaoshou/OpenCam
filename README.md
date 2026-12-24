# OpenCam

[![Latest Release](https://img.shields.io/github/v/release/kaoshou/OpenCam?display_name=tag&sort=semver)](https://github.com/kaoshou/OpenCam/releases/latest)
[![License: AGPL-3.0-or-later](https://img.shields.io/badge/License-AGPL--3.0--or--later-blue.svg)](LICENSE)

[English](#english) ｜ [官方網站](https://kaoshou.github.io/OpenCam/) ｜ [下載最新版](https://github.com/kaoshou/OpenCam/releases/latest) ｜ [完整使用說明](docs/USER_GUIDE.zh-TW.md)

OpenCam 是 Windows、macOS 與 Linux（Beta）桌面螢幕錄影工具，讓你錄影、剪輯，再繼續錄影。錄影片段與剪輯保存在可重開的專案中，需要時可輸出 MP4、GIF 或附帶章節與字幕的網頁播放器。

## v1.5.3 更新重點

- 匯出診斷 ZIP 時，日誌只保留時間、等級、部分事件與數據。儲存後可直接預覽內容，再決定是否分享。
- 更新 Windows、macOS 與 Linux 的 FFmpeg 媒體工具，保留原有錄影設定。

[v1.5.3 完整更新說明](docs/releases/v1.5.3.md)

## v1.5.2 更新重點

- 縮短新錄影專案、MP4、GIF 和網頁播放器的預設名稱，降低在多層資料夾中匯出時因路徑過長而失敗的風險。
- 自動命名遇到同名檔案或資料夾時，會加上 `-2`、`-3` 等編號。既有專案不必改名。

[v1.5.2 完整更新說明](docs/releases/v1.5.2.md)

## v1.5.1 更新重點

- 改善長時間錄影及多次暫停後的 MP4 匯出速度，減少重複編碼音訊。
- 修正同時讀取檔案可能干擾 MP4 索引檢查的問題。原始 MKV 保留在專案中。

[v1.5.1 完整更新說明](docs/releases/v1.5.1.md)

## v1.5.0 更新重點

- 在錄影監看列調整音量、靜音或更換音源。更換時會先暫停並儲存片段。
- 麥克風長時間無聲、訊號中斷或錄影寫入停滯時，監看列會顯示提醒。
- 新設定預設按 F9 暫停或繼續，按 Ctrl + F9 開始或停止錄影。自訂快捷鍵會保留。
- 拖曳時間軸即可預覽，MP4 匯出可沿用相容的影音封包。
- 網頁播放器可同時顯示主、副字幕，並可移到影片下方。桌面程式和播放器加入簡體中文。

[v1.5.0 完整更新說明](docs/releases/v1.5.0.md)

## v1.4.1 更新重點

- 錄影監看列首次使用時預設開啟，出現在錄製螢幕的上緣。按住計時區可拖到另一台螢幕，錄製範圍維持原設定。暫停、繼續或隱藏後叫回，都會保留這次錄影的監看位置。
- 點圖釘可切換常駐展開與自動收合。隱藏監看列後，可從主視窗或系統圖示選單叫回。點「畫筆」即可開始手寫註記。
- 改善繁體中文、英文與日文在高縮放比例下的按鈕文字與提示顯示。

[v1.4.1 完整更新說明](docs/releases/v1.4.1.md)

## v1.3.2 更新重點

- 修復救援可直接選擇錄製專案、資料夾或單一工作階段。
- 合併影像相容且音訊同為指定 PCM 格式的完整片段時，可保留原始影像，加快 MP4 匯出。

[v1.3.2 完整更新說明](docs/releases/v1.3.2.md)

## v1.3.1 更新重點

- **MP4 匯出進度更清楚**：重新編碼時依實際處理影格持續更新百分比，改善長時間停在 0% 後突然完成的情況。
- **匯出階段分開顯示**：區分檢查素材、重新編碼、封裝 MP4 與驗證；修正快速匯出改為重新編碼後進度停在 90% 的情況。
- 維持既有編碼品質、原始素材保全及成品驗證；本次改善進度回報，不代表縮短編碼時間。

[v1.3.1 完整更新說明](docs/releases/v1.3.1.md)

## v1.3.0 更新重點

- **升級至 .NET 10 LTS**：各平台程式包內附執行環境，下載安裝後即可使用，不需另外安裝 .NET；macOS 需 15 以上版本及 Apple Silicon。
- **更精確的剪輯**：逐格定位、片段邊界與重點吸附；透過分割、刪除整理片段，支援復原與重做。
- **範圍播放與音量表**：使用 I／O 標記範圍、播放選取範圍及循環試聽，查看效果調整後的預覽混音音量；既有混音不能拆成獨立來源。
- **預覽操作改善**：快速拖曳時合併過期請求，拖曳期間降低預覽畫質、放開後恢復所選畫質；不改變匯出品質。
- **狀態與問題回報更清楚**：區分儲存、預覽與最近輸出狀態；「設定 → 關於本程式 → 支援與診斷」提供日誌資料夾、環境資訊與診斷 ZIP。
- **螢幕註記修正**：調整清除後的畫面更新，避免切換橡皮擦時帶出舊筆跡；補齊 Windows「操作」模式的滑鼠穿透設定。

[v1.3.0 完整更新說明](docs/releases/v1.3.0.md)。Windows／macOS 沿用 OBS 核心，Linux 仍為 Ubuntu x64 Beta；未新增 Windows ARM64 或其他 Linux 發行版支援。

## v1.2.1 更新重點

- **新增 Linux Beta**：提供 x64 安裝包，以 Ubuntu 24.04 LTS 為主要測試目標，提供 X11 錄影、Wayland 選擇螢幕授權，以及專案剪輯與匯出；功能與驗證限制見下方。
- **錄前確認修正**：音訊初始化失敗後保留正確的操作版本資訊，讓介面能接受失敗結果並提供重試。

[v1.2.1 更新說明及 Linux Beta 限制](docs/releases/v1.2.1.md)

## v1.2.0 更新重點

- **加入影片**：剪輯器選取或拖入影片，多檔依序處理並可取消；與錄影片段一起排序、分割、修剪及合併。專案保存素材副本，不修改外部原檔。
- **錄前音量控制與混音試聽**：系統音訊、麥克風各自調整 0–100% 音量，來源與實際混音音量表、五秒試錄回放。確認並開始錄影後記住設定，不改系統音量；仍是一條混音音軌。
- **加快適用情境的匯出**：相容完整片段僅調整音量、靜音或音訊淡入淡出時，保留目前設定及原始解析度可保留影片編碼、只處理音訊；修剪、影像效果或壓縮仍依需要轉檔。
- **常用設定更順手**：記住自動輸出 MP4 的選擇（首次預設開啟）、從設定的儲存位置開啟專案，系統匣選單跟隨程式語言。

[完整更新內容](docs/releases/v1.2.0.md) ｜ [歷史版本](https://github.com/kaoshou/OpenCam/releases)

## 主要功能

- **螢幕與區域錄影**：錄製全螢幕、指定顯示器或自訂矩形區域，提供螢幕編號辨識、5／10／20／30／40 FPS（首次啟動預設 20 FPS）與游標效果。
- **螢幕註記**：錄影中以畫筆、直線、箭頭、方框和圓圈標示內容，調整顏色與粗細，支援橡皮擦、復原、重做及自訂快捷鍵。
- **OBS 核心錄影**：Windows 使用 Windows Graphics Capture，macOS 使用 ScreenCaptureKit；不使用 GDI／FFmpeg 錄影備援。FFmpeg 保留於聲音試錄、預覽、剪輯與匯出。
- **系統聲音與麥克風**：獨立開關音源，查看各自的即時音量，錄製前可試錄及回放確認聲音。可選關閉確認、僅開始錄影時確認（預設），或開始及暫停恢復時都確認；另可啟用麥克風連續無聲 30 秒提醒。
- **專案與繼續錄影**：命名、儲存、重開專案，暫停後編輯，或在既有內容上追加錄影。
- **加入影片**：選取或拖入 MP4／M4V、MOV、MKV／WebM、AVI，實際依編碼支援。限單一影片軌、最多一條音軌、SDR 及寬高不超過 4096 像素。內嵌字幕與章節不自動匯入，SRT／VTT 請另行附加。詳見 [加入影片說明](docs/video-import.md)。
- **影片剪輯**：片段排序、修剪、分割、合併、群組、刪除範圍、復原／重做與改名；可調整音量、靜音、淡入淡出、裁切、縮放及位置。
- **預覽與重點標記**：可調整畫質與預覽大小、全螢幕播放及拖曳定位；錄影時按「標記重點」或快捷鍵（預設 Ctrl+Shift+M），稍後在編輯器定位、改名或刪除。
- **多語字幕與搜尋**：匯入 SRT／VTT，切換字幕語言及外觀；網頁播放器提供逐字稿搜尋、關鍵字標示與點擊跳轉。
- **多種輸出**：整個影片或單一片段可輸出 MP4／GIF；整部影片也可輸出為離線網頁播放器。可設定停止後自動輸出 MP4。
- **錄製內容保存**：原始影片以 MKV 分段保存，剪輯不覆寫素材；提供中斷救援、磁碟空間提醒及錄影中的關閉保護。
- **硬體編碼**：支援 NVIDIA NVENC、Intel QSV、AMD AMF 與 Apple VideoToolbox，並提供 CPU 編碼。
- **匯出品質**：選擇 MP4 或網頁播放器後，可選保留目前設定、標準壓縮或較小檔案，以及原始／最高 1080p／最高 720p。記住上次選擇，保留比例且不放大；壓縮需重新編碼，檔案大小依內容而異。停止後自動輸出仍沿用原設定。
- **繁體中文、簡體中文、英文與日文介面**：時間軸片段右鍵也提供更改名稱、刪除及 MP4／GIF 匯出。

## 下載與安裝

一般使用者只需下載對應平台的程式包。`OpenCam_v1.5.2_CorrespondingSource.tar.gz` 是完整對應原始碼與第三方來源交付包，不是安裝檔；內含原有元件來源封裝、授權與驗證資料。`OpenCam_v1.5.2_SHA256SUMS.txt` 用於核對下載檔案，不需要安裝。GitHub 自動提供的 Source code 下載不取代第三方來源包。

| 平台 | 系統需求 | 下載選項 |
| --- | --- | --- |
| Windows | Windows 10／11，x64 | Setup 安裝版、Portable 免安裝版 |
| macOS | macOS 15 以上，Apple Silicon／arm64 | DMG；不適用 Intel Mac |
| Linux **Beta** | 主要測試目標：Ubuntu 24.04 LTS，x64 | `.deb` 安裝版、`.tar.gz` 免安裝版；功能與驗證限制見下方 |

到 [最新 Release](https://github.com/kaoshou/OpenCam/releases/latest) 下載。套件包含 .NET Runtime 與媒體工具。Windows 錄影所需的 Microsoft Visual C++ 執行階段隨套件附上，不需另外安裝或尋找 DLL。

- **Windows 安裝版**：執行 `OpenCam_v1.5.2_Windows_x64_Setup.exe`。
- **Windows 免安裝版**：完整解壓 `OpenCam_v1.5.2_Windows_x64_Portable.zip`，保留同資料夾的所有檔案，再執行 `OpenCam.exe`。
- **macOS**：打開 `OpenCam_v1.5.2_macOS_arm64.dmg`，將 OpenCam 拖入「應用程式」。首次使用時，在「系統設定 → 隱私權與安全性」允許螢幕／系統音訊錄製及麥克風權限；變更權限後可重新啟動程式。
- **Linux Beta**：下載 `OpenCam_v1.5.2_Linux_x64_Beta.deb`，在檔案所在目錄執行 `sudo apt install ./OpenCam_v1.5.2_Linux_x64_Beta.deb`，完成後從應用程式選單開啟「OpenCam」。相依套件由 APT 處理，需要網路；不要以 root 執行 OpenCam。套件 ID 仍為 `opencam-beta`，方便既有測試版升級。

Linux Beta 目前以 Ubuntu 24.04 LTS x64 為主要測試目標。v1.2.1 曾針對 Ubuntu 25.04 進行 ICU 76 相依套件相容性處理，但該作業系統已於 2026-01-15 終止支援，不再提供一般套件與安全更新，不建議新安裝或作為正式工作環境。其他 Ubuntu 版本的相容性仍須另行確認，包含尚未完成安裝與錄影驗證的 Ubuntu 26.04 LTS。[Ubuntu 官方終止支援公告](https://lists.ubuntu.com/archives/ubuntu-announce/2026-January/000320.html)

Linux Beta 使用 OBS／libobs 與 CPU 編碼。X11 提供教鞭、螢幕註記及全域快捷鍵；Wayland 需先在系統視窗選擇螢幕並授權錄影，目前不提供教鞭、桌面註記及全域快捷鍵。不同硬體、縮放、音訊與 GNOME 版本仍需實機驗證；重要錄影前請先短錄並回放，確認畫面、聲音與輸出結果。
- 此版未提供 Windows 發行者簽章或 Apple Developer ID 公證，首次開啟可能出現安全性提示。請先確認來自本專案官方 Releases；macOS 可參閱 [Apple 的安全開啟說明](https://support.apple.com/zh-tw/102445)。不要停用系統防護；若提示檔案損毀或惡意內容，請停止開啟並回報。

## 開始使用

1. 選擇螢幕或錄影範圍、系統聲音與麥克風。
2. 按「開始錄影」，建立或使用目前專案，依聲音檢查與準備狀態開始錄製。
3. 錄影中可暫停、繼續及標記重點；暫停並保存片段後可開啟編輯器。
4. 完成後停止錄影，可自動輸出 MP4，或稍後透過「輸出…」選擇 MP4、GIF、網頁播放器。
5. 若只需要其中一段，在片段清單或時間軸按右鍵，移至「匯出片段…」再選擇格式。

儲存專案與輸出影片是不同操作。請保留整個專案資料夾（包含錄影片段、字幕及重點資料），不要只搬移 `project.opencam`。字幕可在預覽和網頁播放器中顯示，不會直接加到 MP4 或 GIF 畫面上。剪輯後請確認字幕時間是否仍與影片同步。

網頁輸出包含 `index.html`、`media.mp4` 與 `opencam-player.js`，請一起搬移或上傳。GIF 沒有音訊；長影片或原始解析度需要較多轉換時間與暫存磁碟空間。相容完整片段可快速輸出，裁剪與效果等操作可能需要重新轉檔。

## 熟悉的使用方式：快速上手

OpenCam 結合 oCam 簡單易用的錄影概念，以及 EverCam 製作數位教材的工作流程。以下提供相近體驗的設定方式，讓熟悉這兩款工具的使用者快速上手。

### oCam 使用者：錄完自動產出影片

oCam 是輕巧好用、錄完即產出影片的工具。若希望類似體驗，勾選「停止錄影後自動輸出 MP4」，停止後等待自動輸出完成；亦可手動匯出 GIF（沒有音訊）。OpenCam 另外保留專案與 MKV 原始素材，方便續錄及編輯。

### EverCam 使用者：分段教學與剪輯

1. 錄製前新增錄製專案，命名並確認保存位置。
2. 游標樣式選「虛擬教鞭」，再選樣式與大小。
3. 開始錄影，可暫停／繼續，或停止後再開始，程式自動分段。
4. 「編輯錄製內容」可分割、合併、修剪、重排，並匯入多重 SRT／VTT 字幕。
5. 輸出 MP4 或含章節、字幕與逐字稿的網頁播放器。

教鞭提供暖白橙端、藍綠銀白、圓頭短棒與高對比黑金，各可選較小／標準／加大。效果直接錄入影片，事後不能更換；正式講解前先短錄並回放，確認畫面、聲音與同步。上述是相近工作流程，不代表與 oCam／EverCam 專案格式相容或具關聯。

oCam、EverCam 名稱及相關商標屬各自權利人所有；此處僅作使用方式說明，無合作或背書關係。

## 介面預覽

主畫面、音訊控制、設定、剪輯器與網頁播放器以 OpenCam v1.5.0 搭配示範資料呈現。點選圖片可查看原尺寸。

[![錄影主畫面](docs/images/preview_main_zhtw.png)](docs/images/preview_main_zhtw.png)
[![螢幕註記示意](docs/images/preview_annotations.png)](docs/images/preview_annotations.png)
[![螢幕註記工具列](docs/images/preview_annotation_toolbar_zhtw.png)](docs/images/preview_annotation_toolbar_zhtw.png)
[![錄影前音訊確認](docs/images/preview_audio_zhtw.png)](docs/images/preview_audio_zhtw.png)
[![監看列的音量與音源控制](docs/images/preview_live_audio_zhtw.png)](docs/images/preview_live_audio_zhtw.png)
[![偏好設定](docs/images/preview_settings_zhtw.png)](docs/images/preview_settings_zhtw.png)
[![錄製內容編輯器](docs/images/preview_editor_zhtw.png)](docs/images/preview_editor_zhtw.png)
[![網頁播放器的主字幕、副字幕與位置設定](docs/images/preview_subtitles_zhtw.png)](docs/images/preview_subtitles_zhtw.png)
[![網頁播放器在影片下方顯示中英雙字幕，右側可搜尋逐字稿](docs/images/preview_player_zhtw.png)](docs/images/preview_player_zhtw.png)

## 授權

OpenCam 自有原始碼採 [GNU Affero General Public License v3.0 或後續版本](LICENSE)（AGPL-3.0-or-later）。版權與原始碼資訊見 [NOTICE.md](NOTICE.md)；FFmpeg、.NET Runtime、字型及其他元件適用各自授權，詳見 [第三方聲明](THIRD-PARTY-NOTICES.md) 及套件內附文件。

軟體依「現狀」提供。錄製時請遵守適用的隱私、保密與著作權規範。

---

## English

[Official website](https://kaoshou.github.io/OpenCam/) | [Download latest](https://github.com/kaoshou/OpenCam/releases/latest) | [User guide](docs/USER_GUIDE.en-US.md)

OpenCam is a desktop screen recorder for Windows, macOS and Linux (Beta). Record, edit, and continue recording in a project you can save and reopen, then export MP4, GIF, or a Web player with chapters and captions.

### What's new in v1.5.3

- Exported diagnostic logs retain only timestamps, severity levels, selected events and metrics. Preview the saved ZIP before deciding whether to share it.
- Updated FFmpeg media tools on Windows, macOS and Linux while preserving recording preferences.

[Full v1.5.3 release notes](docs/releases/v1.5.3.md)

### What's new in v1.5.2

- Shorter default names for new projects, MP4s, GIFs and web players reduce the risk of export failures in deeply nested folders.
- Automatic naming adds `-2`, `-3` and so on when a name is taken. Existing projects keep their names.

[Full v1.5.2 release notes](docs/releases/v1.5.2.md)

### What's new in v1.5.1

- Faster MP4 export for long recordings and sessions with multiple pauses, with less audio re-encoding.
- Fixed interference between concurrent file reads and MP4 index checks. Original MKV files remain in the project.

[Full v1.5.1 release notes](docs/releases/v1.5.1.md)

### What's new in v1.5.0

- Adjust, mute or switch audio sources from the monitor bar. Switching pauses and saves the segment.
- The monitor bar warns about prolonged microphone silence, lost signals and stalled recording writes.
- New installations use F9 to pause or resume and Ctrl + F9 to start or stop recording. Existing custom shortcuts are preserved.
- Preview while dragging the timeline and reuse compatible video and audio packets for MP4 export.
- Show two subtitles inside or below the video. Simplified Chinese is available in the app and the web player.

[Full v1.5.0 release notes](docs/releases/v1.5.0.md)

### What's new in v1.4.1

- On first use, the recording monitor opens at the top of the display being recorded. Drag the timer to another display while keeping the same capture area. Pausing, resuming, or hiding and reopening the bar preserves its location for that recording.
- Use the pushpin to switch between keeping the controls open and letting them collapse. Bring a hidden bar back from the main window or tray menu. Select **Pen** to start drawing.
- Improved button labels and tooltips at high display scales in Traditional Chinese, English and Japanese.

[Full v1.4.1 notes](docs/releases/v1.4.1.md)

### What's new in v1.3.2

- Recover directly from a recording project, folder or individual session.
- Export compatible whole H.264 clips with matching PCM audio faster by preserving the encoded video.

[Full v1.3.2 notes](docs/releases/v1.3.2.md)

### What's new in v1.3.1

- **Clearer MP4 export progress**: report actual processed frames during re-encoding, addressing a prolonged 0% followed by sudden completion.
- **Distinct export stages**: identify source inspection, re-encoding, MP4 packaging and verification. Fix progress staying at 90% when fast export falls back to re-encoding.
- Encoding quality, original-media protection and output verification are unchanged. This improves progress reporting, not encoding speed.

[Full v1.3.1 notes](docs/releases/v1.3.1.md)

### What's new in v1.3.0

- **Upgrade to .NET 10 LTS**: every application package includes its runtime; no separate .NET installation is needed. macOS requires version 15 or later on Apple Silicon.
- **Precise editing**: frame stepping and snapping to clip edges/bookmarks; split and delete unwanted clips, with undo and redo while preserving source media.
- **Range playback and mix levels**: mark a range with I/O, play or repeat it, and view actual post-effect preview mix levels. Already mixed inputs cannot be separated.
- **Preview scheduling**: coalesce obsolete requests while scrubbing, lower preview quality during dragging and restore the selected quality on release. Export quality is unchanged.
- **Clearer status and support**: distinguish saving, preview errors and latest exports. Settings → About → Support and diagnostics offers logs, environment information and diagnostic ZIP export.
- **Annotation fixes**: keep the cleared drawing surface updated when switching to the eraser, and complete the Windows mouse pass-through policy in Operate mode.

[Full v1.3.0 notes](docs/releases/v1.3.0.md). Windows/macOS retain OBS recording; Linux remains Ubuntu x64 Beta. Windows ARM64 and additional Linux distributions are not added.

### What's new in v1.2.1

- **Linux Beta:** x64 packages with Ubuntu 24.04 LTS as the primary test target, offering X11 and authorized Wayland recording, project editing and export; feature and validation limits are listed below.
- **Audio-preflight recovery:** retain the operation revision on initialization failure so the UI accepts the failure and allows retry.

[v1.2.1 release notes and Linux Beta limitations](docs/releases/v1.2.1.md)

### What's new in v1.2.0

- **Add Video:** select files or drop them into the editor. Multiple files are processed in order, with progress and cancellation. Edit imported and recorded clips together; project-owned copies leave external originals unchanged.
- **Preflight audio balance:** independent 0–100% system-audio and microphone gains, source and mixed meters, and five-second mixed trial playback. Confirming recording remembers gains without changing OS volume. Recordings still contain one mixed track.
- **Faster eligible exports:** compatible whole clips with only volume, mute or audio-fade changes retain encoded video at Keep current settings and original resolution. Trims, visual effects and compression still render as needed.
- **Everyday preferences:** remember automatic MP4 export (enabled on first launch), open projects from the configured storage location, and localize the tray menu without bilingual labels.

[Full release notes](docs/releases/v1.2.0.md) | [Previous releases](https://github.com/kaoshou/OpenCam/releases)

### Features

- **Screen and region capture**: Record a whole screen, selected display or custom rectangle, with display identification, 5/10/20/30/40 FPS (20 FPS on first launch) and cursor effects.
- **OBS-core recording**: Windows Graphics Capture on Windows and ScreenCaptureKit on macOS, without GDI/FFmpeg recording fallback. FFmpeg remains for audio trials, preview, editing and export.
- **System audio and microphone**: Enable each input independently, view separate live levels, and check sound through a trial and replay. Choose audio checks off, at recording start only (default), or at both start and resume. Optional reminders warn after 30 seconds of microphone silence.
- **Projects and continued recording**: Name, save and reopen projects, edit after pausing, and append new recordings.
- **Video import**: MP4/M4V, MOV, MKV/WebM or AVI, subject to codec support. Currently one video stream, at most one audio stream, SDR and dimensions up to 4096 pixels. Embedded captions and chapters are not imported; attach SRT/VTT separately.
- **Video editing**: Reorder, trim, split, merge, group, delete ranges, undo/redo and rename clips. Adjust volume, mute, fades, crop, scale and position.
- **Preview and bookmarks**: Adjust quality/size, play fullscreen and scrub. Mark important moments while recording using the button or shortcut (default Ctrl+Shift+M), then seek, rename or delete them in the editor.
- **Multilingual captions and search**: Import SRT/VTT, select language/appearance, and search transcripts with highlighting and click-to-seek in Web exports.
- **Export options**: Export the whole video or a selected clip as MP4/GIF, or the whole video as an offline Web player. Optional automatic MP4 export on stop.
- **Recording preservation**: Keep original MKV segments while editing, with interruption recovery, disk-space reminders and close protection during recording.
- **Hardware encoding**: NVIDIA NVENC, Intel QSV, AMD AMF and Apple VideoToolbox, with CPU encoding available.
- **Export quality**: After selecting MP4 or Web player, choose Keep current settings, Standard compression or Smaller file, with original/up to 1080p/up to 720p resolution. The last choice is remembered; aspect ratio is preserved without upscaling. Compression re-encodes and size depends on content. Automatic export on stop retains its existing settings.
- **Traditional Chinese, Simplified Chinese, English and Japanese interfaces**: Timeline clip context menus also offer Rename, Delete and MP4/GIF export.

### Download and install

Most users only need their platform's application package. `OpenCam_v1.5.2_CorrespondingSource.tar.gz` contains corresponding sources, original component archives, license notices and verification metadata; it is not an installer. `OpenCam_v1.5.2_SHA256SUMS.txt` verifies downloads and does not need installation. GitHub's automatic Source code downloads do not replace third-party source delivery.

| Platform | Requirements | Downloads |
| --- | --- | --- |
| Windows | Windows 10/11, x64 | Setup installer or Portable ZIP |
| macOS | macOS 15+, Apple Silicon/arm64 | DMG; not for Intel Macs |
| Linux **Beta** | Primary test target: Ubuntu 24.04 LTS, x64 | `.deb` installer or `.tar.gz` archive; feature and validation limits below |

Download from the [latest Release](https://github.com/kaoshou/OpenCam/releases/latest). Packages include .NET Runtime and media tools. The required Windows Microsoft Visual C++ recording runtime is bundled app-locally; no separate runtime installation or DLL download is needed.

- **Windows installer**: Run `OpenCam_v1.5.2_Windows_x64_Setup.exe`.
- **Windows portable**: Fully extract `OpenCam_v1.5.2_Windows_x64_Portable.zip`, keep all companion files together, then run `OpenCam.exe`.
- **macOS**: Open `OpenCam_v1.5.2_macOS_arm64.dmg` and drag OpenCam into Applications. Allow screen/system-audio recording and microphone access in System Settings → Privacy & Security. Restart OpenCam after changing permissions if needed.
- **Linux Beta**: install `OpenCam_v1.5.2_Linux_x64_Beta.deb` with `sudo apt install ./OpenCam_v1.5.2_Linux_x64_Beta.deb`, then open **OpenCam** from the application menu. APT resolves dependencies and requires network access. Never run OpenCam as root. The package ID remains `opencam-beta` for upgrades.

Linux Beta currently targets Ubuntu 24.04 LTS x64 for primary testing. v1.2.1 included ICU 76 dependency compatibility work for Ubuntu 25.04, but that operating system reached end of life on 2026-01-15 and no longer receives regular package or security updates. It is not recommended for new installations or production use. Other Ubuntu versions require separate compatibility validation, including Ubuntu 26.04 LTS, for which OpenCam installation and recording validation has not been completed. [Official Ubuntu end-of-life announcement](https://lists.ubuntu.com/archives/ubuntu-announce/2026-January/000320.html)

Linux Beta uses OBS/libobs and CPU encoding. X11 offers teaching pointers, annotations and global shortcuts. Wayland records a screen selected through system consent; teaching pointers, desktop annotations and global shortcuts are not included yet. Hardware, audio, scaling and GNOME versions still need real-device validation. Before important work, make a short recording and replay it to check the picture, sound and exported output.
- This version does not provide Windows publisher signing or Apple Developer ID notarization, so first launch may show a security warning. Confirm the download came from this project's official Releases; see [Apple's safe-opening guidance](https://support.apple.com/en-us/102445) on macOS. Do not disable system protection. Stop and report warnings about damaged files or malware.

### Getting started

1. Choose the recording display/region and audio inputs.
2. Select Start Recording, create or use the current project, and follow the audio-check/preparation status.
3. Pause, resume or add bookmarks while recording. Open the editor after pausing and saving a segment.
4. Stop to export MP4 automatically, or use Export… later for MP4, GIF or Web player.
5. To export one clip, right-click it in the clip list or timeline and hover Export clip… to choose a format.

Saving a project does not export a video. Keep the entire project folder, including recordings, subtitles and bookmarks, rather than moving only `project.opencam`. Subtitles appear in the preview and web player. MP4 and GIF exports do not include them in the picture. Check subtitle timing after editing.

Web exports contain `index.html`, `media.mp4` and `opencam-player.js`; move or upload them together. GIF has no audio, and long videos or original-resolution exports require more time and temporary disk space. Compatible complete clips can use fast export, while trims and effects may require rendering.

### Familiar workflows: quick start

#### For oCam users: record to MP4

For a familiar record-to-file workflow, enable **Auto-export MP4 on stop**, then wait for export to finish after stopping. GIF export is also available without audio. OpenCam additionally preserves the project and original MKV media for editing and continued recording.

#### For EverCam users: segmented teaching videos

1. Create and name a recording project before recording.
2. Choose **Presentation stick** in cursor styles, then select its style and size.
3. Start recording, pause/resume freely, or stop and start again. OpenCam creates segments automatically.
4. Open **Edit recording** to split, merge, trim and reorder clips, and import multiple SRT/VTT subtitle tracks.
5. Export MP4 or a Web player with chapters, captions and transcripts.

Choose Warm ivory, Teal silver, Round short stick or High-contrast gold in Small, Standard or Large. Pointers are recorded into the video and cannot be replaced afterwards. Make a short test and check picture, sound and synchronization first. These workflows do not imply project-format compatibility or affiliation with oCam/EverCam.

### Interface preview

The recording, audio, settings, editor and player screenshots show OpenCam v1.5.0 with sample data. Select an image to view it full size.

[![Recording home](docs/images/preview_main_enus.png)](docs/images/preview_main_enus.png)
[![Screen annotation illustration](docs/images/preview_annotations.png)](docs/images/preview_annotations.png)
[![Screen annotation toolbar](docs/images/preview_annotation_toolbar_enus.png)](docs/images/preview_annotation_toolbar_enus.png)
[![Audio preflight](docs/images/preview_audio_enus.png)](docs/images/preview_audio_enus.png)
[![Monitor bar audio controls](docs/images/preview_live_audio_enus.png)](docs/images/preview_live_audio_enus.png)
[![Preferences](docs/images/preview_settings_enus.png)](docs/images/preview_settings_enus.png)
[![Recording editor](docs/images/preview_editor_enus.png)](docs/images/preview_editor_enus.png)
[![Web player settings for primary and secondary subtitles and their position](docs/images/preview_subtitles_enus.png)](docs/images/preview_subtitles_enus.png)
[![Web player with English and Traditional Chinese captions below the video and a searchable transcript](docs/images/preview_player_enus.png)](docs/images/preview_player_enus.png)

### License

OpenCam-owned source code is licensed under the [GNU Affero General Public License v3.0 or later](LICENSE) (AGPL-3.0-or-later). See [NOTICE.md](NOTICE.md) for copyright/source information and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) plus the bundled notices for FFmpeg, .NET Runtime, fonts and other components.

The software is provided as is. Follow applicable privacy, confidentiality and copyright laws when recording.
