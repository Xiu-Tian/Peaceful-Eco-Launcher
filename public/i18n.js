import { messages } from './messages.js';

const storageKey = 'pel.language.v1';
const languages = new Map([['zh-CN', '简体中文'], ['zh-TW', '繁體中文'], ['en-US', 'English']]);
let language = 'zh-CN';

// Only load the local dictionaries when a Traditional UI needs free-form
// launcher copy. Never send content to a service or replace the source data.
let traditional, loadingTraditional;
function traditionalCopy(source) {
  if (traditional) return traditional(source);
  loadingTraditional ??= import('./traditional.bundle.js').then(({ Converter }) => {
    traditional = Converter({ from: 'cn', to: 'twp' });
    // The user may have switched languages or opened another page while loading.
    if (language === 'zh-TW') localizeTree(document.body);
  }).catch(() => console.warn('PEL: Traditional Chinese dictionary unavailable'));
  return source;
}

// Content translation is separate from the offline launcher UI dictionary.
export function contentTranslationEnabled() {
  return language !== 'en-US';
}

export function languageChoices(name) {
  return [...languages].map(([code, label]) =>
    `<label translate="no" lang="${code}"><input type="radio" data-language name="${name}" value="${code}"${code === language ? ' checked' : ''}><span>${label}</span></label>`
  ).join('');
}

// Only match complete UI strings. Keep interpolations narrow so paths, log
// lines and arbitrary resource descriptions aren't rewritten word by word.
const patterns = [
  [/^已重新连接 (.+)，游戏安装位置没有改变$/, '已重新連接 $1，遊戲安裝位置沒有改變', 'Reconnected $1. The game has not moved.'],
  [/^正在读取「(.+)」的最新游戏日志…$/, '正在讀取「$1」的最新遊戲記錄…', 'Reading the latest game log for “$1”…'],
  [/^已复制「(.+)」的最新游戏日志(.*)。已隐藏常见敏感信息，请检查后再粘贴。不会自动发送。$/,
    '已複製「$1」的最新遊戲記錄$2。已隱藏常見敏感資訊，請檢查後再貼上。不會自動傳送。',
    'Copied the latest game log for “$1”$2. Common sensitive details are hidden. Review before pasting. Nothing is sent automatically.'],
  [/^「(.+)」缺少必要文件，可能是下载中断或文件被删。你可以补全缺失文件，也可以删除这个不完整版本。$/,
    '「$1」缺少必要檔案，可能是下載中斷或檔案遭刪除。你可以修復缺失的檔案，或刪除這個不完整的版本。',
    '“$1” is missing required files. The download may have been interrupted or files may have been removed. You can repair the installation or delete this incomplete version.'],
  [/^确定删除「(.+)」吗？将删除该版本目录和对应的实例目录，里面的存档、模组和配置也会被删除。请先备份重要文件。$/,
    '確定刪除「$1」嗎？將刪除此版本目錄和對應的實例目錄，裡面的存檔、模組與設定也會被刪除。請先備份重要檔案。',
    'Delete “$1”? This removes the version and instance folders, including the saves, mods and settings inside them. Back up important files first.'],
  [/^夸克下载设置保存失败：(.+)$/, '夸克下載設定儲存失敗：$1', 'Could not save Quark download settings: $1'],
  [/^(.+)。请在内置浏览器中选中更新包，点击「下载」。夸克可能转存文件，开发者可能获得推广收益。校验通过后自动重启安装。$/, '$1。請在內建瀏覽器中選取更新檔，點選「下載」。夸克可能轉存檔案，開發者可能獲得推廣收益。驗證後自動重新啟動安裝。', '$1. Select the update in the built-in browser and click Download. Quark may save a copy to your drive, which may earn the developer a referral fee. PEL will restart and install after verification.'],
  [/^(.+)。请在内置浏览器中选中更新包，点击「下载」。夸克可能转存文件，开发者可能获得推广收益。校验后可取消安装并重复测试，确认安装会替换实验版。$/, '$1。請在內建瀏覽器中選取更新檔，點選「下載」。夸克可能轉存檔案，開發者可能獲得推廣收益。驗證後可取消安裝並重複測試。確認安裝會取代實驗版。', '$1. Select the update in the built-in browser and click Download. Quark may save a copy to your drive, which may earn the developer a referral fee. After verification, you can skip installation and repeat the test. Installing replaces the test build.'],
  [/^(.+)。PEL 将打开夸克分享页并尝试自动下载。夸克会将更新包转存到你的网盘，开发者可能获得推广收益。校验通过后自动重启安装。$/, '$1。PEL 將開啟夸克分享頁並嘗試自動下載。夸克會將更新包轉存到你的網盤，開發者可能獲得推廣收益。驗證後自動重新啟動安裝。', '$1. PEL will try to download the update from Quark. Quark will save a copy to your drive, which may earn the developer a referral fee. PEL will restart and install after verification.'],
  [/^(.+)。PEL 将打开夸克分享页并尝试自动下载。夸克会将更新包转存到你的网盘，开发者可能获得推广收益。校验后可取消安装并重复测试，确认安装会替换实验版。$/, '$1。PEL 將開啟夸克分享頁並嘗試自動下載。夸克會將更新包轉存到你的網盤，開發者可能獲得推廣收益。驗證後可取消安裝並重複測試。確認安裝會取代實驗版。', '$1. PEL will try to download the update from Quark. Quark will save a copy to your drive, which may earn the developer a referral fee. After verification, you can skip installation and repeat the test. Installing replaces the test build.'],
  [/^下载设置保存失败：(.+)$/, '下載設定儲存失敗：$1', 'Could not save download settings: $1'],
  [/^保存 Java 下载源失败：(.+)$/, '儲存 Java 下載來源失敗：$1', 'Could not save the Java download source: $1'],
  [/^刷新下载队列失败：(.+)$/, '重新整理下載佇列失敗：$1', 'Could not refresh the download queue: $1'],
  [/^检查 Java 版本失败：(.+)$/, '檢查 Java 版本失敗：$1', 'Could not check the Java version: $1'],
  [/^Java 下载失败：检查 Java 版本失败：(.+)$/, 'Java 下載失敗：無法檢查 Java 版本：$1', 'Java download failed: could not check the Java version: $1'],
  [/^Java 启动路径不能包含英文分号（;），请修改实例名称或游戏目录：(.+)$/, 'Java 啟動路徑不能包含半形分號（;），請修改實例名稱或遊戲目錄：$1', 'Java launch paths cannot contain semicolons (;). Change the instance name or game folder: $1'],
  [/^当前系统编码（(\d+)）无法完整表示 Java 启动路径，请修改实例名称或游戏目录：(.+)$/, '目前系統編碼（$1）無法完整表示 Java 啟動路徑，請修改實例名稱或遊戲目錄：$2', 'Windows code page $1 cannot represent this Java path. Change the instance name or game folder: $2'],
  [/^实例路径过长，请缩短实例名称或选择更短的游戏目录：(.+)$/, '實例路徑過長，請縮短實例名稱或選擇更短的遊戲目錄：$1', 'Instance path too long. Shorten the name or choose a shorter game folder path: $1'],
  [/^分享文件大小与发布清单不符（应约为 (\d+(?:[.,]\d+)?) MiB），已暂停自动下载，避免重复转存。请等分享更新或导入对应的本地文件。$/, '分享檔案大小與發布清單不符（應約為 $1 MiB）。已暫停自動下載，以免重複轉存。請等分享更新或匯入相符的本機檔案。', 'The shared file size does not match the release manifest (expected about $1 MiB). Automatic download paused to avoid saving another copy. Wait for the shared file to be updated or import the matching local file.'],
  [/^正在从夸克下载 (.+)$/, '正在從夸克下載 $1', 'Downloading from Quark: $1'],
  [/^(?:更新包未通过校验：)?SHA-256 与 (.+) 的发布摘要不一致，已阻止安装。请核对分享文件与发布清单是否来自同一次构建。$/, 'SHA-256 與 $1 的發布摘要不符，已阻止安裝。請確認分享檔案與發布清單來自同一次建置。', 'Installation blocked: the SHA-256 checksum does not match the one published for $1. Check that the shared file and release manifest are from the same build.'],
  [/^已下载并验证 (.+)。PEL 将关闭旧窗口、替换启动器文件并重新打开；游戏数据与账户文件不会移动。$/, '已下載並驗證 $1。PEL 將關閉舊視窗、取代啟動器檔案並重新開啟。遊戲資料與帳號檔案不會移動。', '$1 has been downloaded and verified. PEL will close, replace the launcher and reopen. Game data and account files will stay in place.'],
  [/^更新全部（(\d+)）$/, '全部更新（$1）', 'Update all ($1)'],
  [/^已选择 (\d+) 个（(\d+) 个已启用，(\d+) 个已禁用）$/, '已選取 $1 個（$2 個已啟用，$3 個已停用）', '$1 selected ($2 enabled, $3 disabled)'],
  [/^正在启用 (\d+) 个模组…$/, '正在啟用 $1 個模組…', 'Enabling $1 mods…'],
  [/^正在禁用 (\d+) 个模组…$/, '正在停用 $1 個模組…', 'Disabling $1 mods…'],
  [/^已检查 (\d+) 个文件，(\d+) 个可更新。按当前游戏版本和加载器检查 Modrinth \/ CurseForge 稳定版；未识别、检查失败或需手动下载不代表已是最新。$/, '已檢查 $1 個檔案，$2 個可更新。依遊戲版本和載入器檢查 Modrinth / CurseForge 穩定版。無法辨識、檢查失敗或需手動下載不代表已是最新。', 'Checked $1 files. $2 updates available. Only compatible stable releases on Modrinth / CurseForge are checked. Unrecognized files, failed checks and manual downloads may still need updates.'],
  [/^读取失败：(.+)$/, '讀取失敗：$1', 'Could not load: $1'],
  [/^预设保存在 (.+)。应用时会先备份，再替换预设中列出的文件。$/, '預設檔存放在 $1。套用時會先備份，再取代預設檔列出的檔案。', 'Presets are stored in $1. Applying one backs up and replaces only the listed files.'],
  [/^预设保存在 (.+)。应用时会先备份，再覆盖整个 options\.txt，包括键位、画面和声音设置。$/, '預設檔存放在 $1。套用時會先備份，再覆蓋整份 options.txt，包括按鍵、畫面和音效設定。', 'Presets are stored in $1. Applying one backs up and replaces the entire options.txt file, including controls, graphics and sound.'],
  [/^(.+) 会放回游戏的 mods 文件夹。请先确认这个模组支持当前加载器。$/, '將把 $1 放回遊戲的 mods 資料夾。請先確認這個模組支援目前的載入器。', '$1 will be moved back to the mods folder. Make sure it supports your current loader first.'],
  [/^原版 · 已安装实例，点击查看详情或启动游戏。$/, '原版 · 已安裝，點選查看詳情或啟動遊戲。', 'Vanilla · Installed. Click to view details or play.'],
  [/^原版 · ([\w.+-]+)$/, '原版 · $1', 'Vanilla · $1'],
  [/^(PEACEFUL ECO|Minecraft [\w.+-]+) · 原版( · .+)?$/, '$1 · 原版$2', '$1 · Vanilla$2'],
  [/^(.+) · 显存 ([\d.]+ [GM]B)$/, '$1 · 顯示記憶體 $2', '$1 · $2 VRAM'],
  [/^(.+) · 拖动可调整分组顺序$/, '$1 · 拖曳以調整群組順序', '$1 · Drag to reorder groups'],
  [/^所属目录：(.+) · 拖动排序或放入文件夹，右键分组$/, '所屬目錄：$1 · 拖曳排序或移至資料夾，右鍵分組', 'Folder: $1 · Drag to reorder or move into a folder. Right-click to group.'],
  [/^展开 (.+) 分组$/, '展開 $1 群組', 'Expand $1'],
  [/^折叠 (.+) 分组$/, '摺疊 $1 群組', 'Collapse $1'],
  [/^置顶「(.+)」$/, '釘選「$1」', 'Pin “$1”'],
  [/^取消置顶「(.+)」$/, '取消釘選「$1」', 'Unpin “$1”'],
  [/^(.+) 文件夹菜单$/, '$1 資料夾選單', '$1 folder menu'],
  [/^(.+)（只记录依赖）$/, '$1（僅記錄相依性）', '$1 (dependencies only)'],
  [/^按 PCL2 方式只移动当前版本的 versions\\(.+) 文件夹，保留版本继承关系$/, '只移動 versions\\$1 資料夾，保留版本繼承關係', 'Move only the versions\\$1 folder and keep version inheritance.'],
  [/^PEACEFUL ECO · 基岩版(.*)$/, 'PEACEFUL ECO · 基岩版$1', 'PEACEFUL ECO · Bedrock$1'],
  [/^Minecraft 基岩版 (.+)$/, 'Minecraft 基岩版 $1', 'Minecraft Bedrock $1'],
  [/^基岩版 · (\d+(?:\.\d+)+)$/, '基岩版 · $1', 'Bedrock · $1'],
  [/^可在「下载」页更新到 (.+)。$/, '可在「下載」頁更新至 $1。', 'Update to $1 in Downloads.'],
  [/^选择模组 (.+)$/, '選擇模組 $1', 'Select mod $1'],
  [/^排队中 · (\d+) 项$/, '排隊中 · $1 項', 'Queued: $1'],
  [/^等待中的任务 · (\d+) 项$/, '等候中的任務 · $1 項', 'Pending tasks: $1'],
  [/^(.+) · (\d+) 项$/, '$1 · $2 項', '$1 · Items: $2'],
  [/^已选择 (\d+) 个模组$/, '已選擇 $1 個模組', 'Selected mods: $1'],
  [/^已更新实例内存：(.+)$/, '已更新實例記憶體：$1', 'Instance memory updated: $1'],
  [/^自动下载 Java (\d+)$/, '自動下載 Java $1', 'Download Java $1'],
  [/^这个游戏需要 Java ([\d+–]+)。电脑上没找到可用的 Java。请选择安装盘，再点「自动下载 Java (\d+)」。$/,
    '這個遊戲需要 Java $1。電腦上找不到可用的 Java。請選擇安裝磁碟，再按「自動下載 Java $2」。',
    'This game needs Java $1. No usable Java was found. Choose a drive and select Download Java $2.'],
  [/^这个游戏需要 Java ([\d+–]+)。电脑上最高是 Java (\d+)，但未找到兼容的版本。请选择安装盘，再点「自动下载 Java (\d+)」。$/,
    '這個遊戲需要 Java $1。電腦上最高是 Java $2，但沒有相容的版本。請選擇安裝磁碟，再按「自動下載 Java $3」。',
    'This game needs Java $1. Your newest version is Java $2, but none are compatible. Choose a drive and select Download Java $3.'],
  [/^安装目录：([A-Za-z]:\\PeacefulEcoLauncher\\Java)$/, '安裝目錄：$1', 'Path: $1'],
  [/^读取磁盘失败：(.+)。可前往 Java 下载页手动选择目录。$/, '讀取磁碟失敗：$1。請前往 Java 下載頁手動選擇目錄。', 'Could not read drives: $1. Choose a folder on the Java downloads page.'],
  [/^Java (\d+) 下载未能开始：(.+)$/, '無法開始下載 Java $1：$2', 'Could not start the Java $1 download: $2'],
  [/^Java (\d+) 已加入下载队列，将安装到 (.+)（第 (\d+) 位）$/, 'Java $1 已加入下載佇列，將安裝到 $2（第 $3 順位）', 'Java $1 queued at position $3. Install path: $2'],
  [/^正在下载 Java (\d+)，将安装到 (.+)；可在「任务」页查看进度$/, '正在下載 Java $1，將安裝到 $2；可在「任務」頁檢視進度', 'Downloading Java $1 to $2. See Tasks for progress.'],
  [/^Java (\d+) 已加入下载队列，第 (\d+) 位$/, 'Java $1 已加入下載佇列，第 $2 順位', 'Java $1 queued at position $2.'],
  [/^已开始下载 Java (\d+)，可在「任务」页查看进度$/, '已開始下載 Java $1，可在「任務」頁檢視進度', 'Downloading Java $1. See Tasks for progress.'],
  [/^下载 Java (\d+)$/, '下載 Java $1', 'Download Java $1'],
  [/^删除 Java (\d+)$/, '刪除 Java $1', 'Delete Java $1'],
  [/^本机已有 Java (\d+)，继续将另装一份。$/, '本機已有 Java $1，繼續將另裝一份。', 'Java $1 is installed. This adds another copy.'],
  [/^共 (\d+) 项$/, '共 $1 項', '$1 total'],
  [/^([A-Za-z]:\\ · )?剩余 (\d+ GB)$/, '$1剩餘 $2', '$1$2 free'],
  [/^扫描失败：(.+)$/, '掃描失敗：$1', 'Scan failed: $1'],
  [/^电脑上已有 Java (\d+)，还要再安装一份吗？$/, '已安裝 Java $1。確定要另外安裝一個版本嗎？', 'Java $1 is already installed. Install another copy?'],
  [/^正在读取资源版本（(\d+)\/(\d+)）$/, '正在讀取資源版本（$1/$2）', 'Loading resource versions ($1/$2)'],
  [/^正在读取资源版本（(.+)）$/, '正在讀取資源版本（$1）', 'Loading resource versions ($1)'],
  [/^正在计算 (.+) 兼容方案$/, '正在計算 $1 相容方案', 'Checking compatibility for $1'],
  [/^读取正式版列表失败：(.+)$/, '讀取正式版清單失敗：$1', 'Could not load releases: $1'],
  [/^无法获取实例：(.+)$/, '無法取得實例：$1', 'Could not load instances: $1'],
  [/^下载运行库：(.+)$/, '下載執行階段程式庫：$1', 'Downloading library: $1'],
  [/^下载更新：(.+)$/, '下載更新：$1', 'Downloading update: $1'],
  [/^获取资源索引 (.+)$/, '取得資源索引 $1', 'Fetching asset index $1'],
  [/^(\d+) 秒$/, '$1 秒', '$1s'],
  [/^(\d+) 分 (\d+) 秒$/, '$1 分 $2 秒', '$1m $2s'],
  [/^(\d+) 小时 (\d+) 分$/, '$1 小時 $2 分', '$1h $2m'],
  [/^找到 (\d+) 个 Java$/, '找到 $1 個 Java', 'Java installations: $1'],
  [/^(\d+) 个模组$/, '$1 個模組', 'Mods: $1'],
  [/^(\d+) 个地图$/, '$1 個地圖', 'Maps: $1'],
  [/^(\d+) 个皮肤$/, '$1 個外觀', 'Skins: $1'],
  [/^☆ 收藏皮肤（(\d+)）$/, '☆ 收藏外觀（$1）', '☆ Skins ($1)'],
  [/^模组 · (.+)$/, '模組 · $1', 'Mod · $1'],
  [/^资源来源：(.+)$/, '資源來源：$1', 'Source: $1'],
  [/^共 (\d+) 个版本（版本列表来自 BMCLAPI）$/, '共 $1 個版本（版本清單來自 BMCLAPI）', '$1 versions (list from BMCLAPI)'],
  [/^共 (\d+) 个版本 · 已按 OptiFine 的要求筛选（版本列表来自 BMCLAPI）$/, '共 $1 個版本 · 已依 OptiFine 的需求篩選（版本清單來自 BMCLAPI）', '$1 versions filtered for OptiFine compatibility (list from BMCLAPI)'],
  [/^已检查的版本：(.+)$/, '已檢查的版本：$1', 'Checked version: $1'],
  [/^(.+) 暂时没有适用于 Minecraft (.+) 的版本。$/, '$1 暫時沒有適用於 Minecraft $2 的版本。', 'No version of $1 is available for Minecraft $2.'],
  [/^OptiFine (.+) · 已通过启动测试$/, 'OptiFine $1 · 已通過啟動測試', 'OptiFine $1 · Launch tested'],
  [/^OptiFine (.+) · 仅版本匹配$/, 'OptiFine $1 · 僅版本相符', 'OptiFine $1 · Version match only'],
  [/^自动选择适用于 (.+) 的最新兼容版本$/, '自動選擇適用於 $1 的最新相容版本', 'Automatically select the latest compatible version for $1'],
  [/^(\d+) \/ (\d+) 个文件 · 失败 (\d+)$/, '$1 / $2 個檔案 · 失敗 $3', '$1 / $2 files · $3 failed'],
  [/^(\d+) \/ (\d+) 个文件$/, '$1 / $2 個檔案', '$1 / $2 files'],
  [/^该目录已有同名实例正在创建或排队：「(.+)」$/, '此目錄已有同名實例正在建立或排隊：「$1」', 'An instance named “$1” is already being created or queued in this folder.'],
  [/^安装进度 (\d+)%$/, '安裝進度 $1%', 'Installing: $1%'],
  [/^步骤 (\d+) \/ (\d+)$/, '步驟 $1 / $2', 'Step $1 of $2'],
  [/^恢复原始文件名（(\d+)）$/, '還原原始檔名（$1）', 'Restore original filenames ($1)'],
  [/^检测中 (\d+\/\d+)$/, '偵測中 $1', 'Checking $1'],
  [/^查看详情（(\d+)）$/, '檢視詳情（$1）', 'Details ($1)'],
  [/^已安装 ([\d.]+) · 仅基岩版需要$/, '已安裝 $1 · 僅基岩版需要', 'Installed $1 · Bedrock only'],
  [/^第 (\d+) \/ (\d+) 页$/, '第 $1 / $2 頁', 'Page $1 of $2'],
  [/^第 (\d+) 张$/, '第 $1 張', 'Slide $1'],
  [/^第 (\d+-\d+) 个 \/ 共 (\d+) 个$/, '第 $1 個 / 共 $2 個', '$1 of $2'],
  [/^共 (\d+) 个资源$/, '共 $1 個資源', 'Resources: $1'],
  [/^共 (\d+) 个服务器$/, '共 $1 個伺服器', 'Servers: $1'],
  [/^(?:共 )?(\d+) 个版本$/, '$1 個版本', 'Versions: $1'],
  [/^(\d+) 个存档$/, '$1 個存檔', 'Worlds: $1'],
  [/^已导入 (\d+) 个目录，剩余 (\d+) 个可导入。$/, '已匯入 $1 個目錄，剩餘 $2 個可匯入。', 'Folders imported: $1. Remaining: $2.'],
  [/^已导入 (\d+) 个游戏目录，游戏库已刷新$/, '已匯入 $1 個遊戲目錄，遊戲庫已重新整理', 'Imported $1 game folders and refreshed the library.'],
  [/^搜索失败：(.+)$/, '搜尋失敗：$1', 'Search failed: $1'],
  [/^选择导入目录 (.+)$/, '選擇匯入目錄 $1', 'Select folder to import: $1'],
  [/^(\d+) 个版本（显示前 120 个，搜索可缩小范围）$/, '$1 個版本（顯示前 120 個，可搜尋）', 'Showing the first 120 of $1 versions. Search to narrow results.'],
  [/^更新提醒已暂停至 (.+)，仍可手动检查。$/, '更新提醒已暫停至 $1，仍可手動檢查。', 'Alerts paused until $1. You can still check manually.'],
  [/^发现新版本 (.+)$/, '發現新版本 $1', 'Update available: $1'],
  [/^(.+) · 更新公告$/, '$1 · 更新公告', '$1 · Release notes'],
  [/^找到 (\d+) 个游戏文件夹（(\d+) 个来自启动器设置），可导入 (\d+) 个。点「管理存储位置」查看。$/, '找到 $1 個遊戲資料夾（$2 個來自啟動器設定），可匯入 $3 個。按「管理儲存位置」查看。', 'Found $1 game folders ($2 from launcher settings). Available to import: $3. Select Manage storage to review.'],
  [/^检测完成：发现 (\d+) 个游戏目录。$/, '偵測完成：找到 $1 個遊戲目錄。', 'Game directories found: $1.'],
  [/^找到 (\d+) 个游戏目录，(\d+) 个可导入。$/, '找到 $1 個遊戲目錄，$2 個可匯入。', 'Found $1 game directories. Available to import: $2.'],
  [/^上次登录：([\d/ :.-]+)$/, '上次登入：$1', 'Last login: $1'],
  [/^确定删除「(.+)」吗？只会从 PEL 移除账号和保存的登录信息。游戏、存档和模组都会保留。$/,
    '確定刪除「$1」嗎？只會從 PEL 移除帳號和儲存的登入資訊。遊戲、存檔和模組都會保留。',
    'Remove “$1”? PEL will remove only the account and its saved sign-in information. Your games, saves, and mods will be kept.'],
  [/^需要 Java (\d+)$/, '需要 Java $1', 'Java $1 required'],
  [/^这个游戏需要 Java ([\d+–]+)，但你手动选择了 Java (\d+)。点「更换 Java 版本」，改为自动选择或换成符合要求的版本。$/,
    '這個遊戲需要 Java $1，但你手動選擇了 Java $2。按「更換 Java 版本」，改成自動選擇或符合要求的版本。',
    'This game needs Java $1. You selected Java $2. Select Change Java version and choose automatic selection or a compatible version.'],
  [/^安装位置：(.+)$/, '安裝位置：$1', 'Location: $1'],
  [/^模组：(.+)$/, '模組：$1', 'Mods: $1'],
  [/^正在读取 ([A-Za-z]+) 的版本列表…$/, '正在讀取 $1 版本清單…', 'Loading $1 versions…'],
  [/^正版账号 · (\d+) 个实例$/, '正版帳號 · $1 個實例', 'Microsoft · Games: $1'],
  [/^离线账号 · (\d+) 个实例$/, '離線帳號 · $1 個實例', 'Offline · Games: $1'],
  [/^第三方账号 · (\d+) 个实例$/, '第三方帳號 · $1 個實例', 'Third-party · Games: $1'],
  [/^(\d+) 个$/, '$1 個', '$1'],
  [/^(\d+) 个目录$/, '$1 個目錄', 'Folders: $1'],
  [/^(\d+) 个文件$/, '$1 個檔案', 'Files: $1'],
  [/^(\d+) 项$/, '$1 項', 'Items: $1'],
  [/^(\d+) 个资源$/, '$1 個資源', 'Resources: $1'],
  [/^(\d+) 个实例$/, '$1 個實例', 'Instances: $1'],
  [/^(\d+) 台$/, '$1 臺', 'Devices: $1'],
  [/^点击添加账号 · (\d+) 个实例$/, '點選新增帳號 · $1 個實例', 'Add account · Games: $1'],
  [/^(\d+) 首(?:歌曲)?$/, '$1 首歌曲', 'Tracks: $1'],
  [/^(\d+) 首歌曲 · 离线列表$/, '$1 首歌曲 · 離線清單', 'Tracks: $1 · Offline'],
  [/^资源购物车（(\d+)）$/, '資源購物車（$1）', 'Cart ($1)'],
  [/^自动补齐的模组前置 · (\d+) 个$/, '自動補齊的模組前置 · $1 個', 'Added dependencies: $1'],
  [/^待安装 (\d+) 个，已有 (\d+) 个( · .+)?$/, '待安裝 $1 個，已有 $2 個$3', 'To install: $1 · Already installed: $2$3'],
  [/^(\d+) 个文件( · [\d.]+ [KMGT]?B)?$/, '$1 個檔案$2', 'Files: $1$2'],
  [/^待补齐文件（(\d+)\/(\d+)）$/, '待補齊檔案（$1/$2）', 'Manual files ($1/$2)'],
  [/^☆ 收藏模组（(\d+)）$/, '☆ 收藏模組（$1）', '☆ Mods ($1)'],
  [/^加入购物车（匹配 (\d+) 项）$/, '加入購物車（符合 $1 項）', 'Add matches to cart ($1)'],
  [/^☆ 收藏地图（(\d+)）$/, '☆ 收藏地圖（$1）', '☆ Maps ($1)'],
  [/^☆ 收藏基岩版资源（(\d+)）$/, '☆ 收藏基岩版資源（$1）', '☆ Bedrock ($1)'],
  [/^(\d+) 个基岩版资源$/, '$1 個基岩版資源', 'Bedrock resources: $1'],
  [/^搜索关键词：(.+)$/, '搜尋關鍵字：$1', 'Search term: $1'],
  [/^已交给 Minecraft 导入 (\d+) 项资源，请在游戏内查看结果。$/, '已交給 Minecraft 匯入 $1 項資源，請在遊戲內查看結果。', 'Sent $1 files to Minecraft. Check the result in the game.'],
  [/^已交给 Minecraft 导入 (.+)，请在游戏内查看结果。$/, '已交給 Minecraft 匯入 $1，請在遊戲內查看結果。', 'Sent $1 to Minecraft. Check the result in the game.'],
  [/^([\d.]+ GB)（自动）$/, '$1（自動）', '$1 (auto)'],
  [/^([\d.]+ GB)（实例）$/, '$1（實例）', '$1 (instance)'],
  [/^推荐 ([\d.]+ GB)$/, '建議 $1', 'Recommended: $1'],
  [/^游戏分配超出当前可用内存 ([\d.]+ GB)$/, '超出可用記憶體 $1', 'Over available RAM by $1'],
  [/^游戏至少需要 ([\d.]+ GB)，目前只能分配 ([\d.]+ GB)。请关闭不用的程序再试。$/, '遊戲至少需要 $1，目前只能分配 $2。請關閉不用的程式後再試。', 'The game needs at least $1, but only $2 can be allocated right now. Close unused apps and try again.'],
  [/^这个实例单独设置了 ([\d.]+ GB) 内存，默认设置仍为「自动」。$/, '這個實例單獨設定了 $1 記憶體，預設仍為「自動」。', 'This instance has its own $1 memory setting. The default is still Auto.'],
  [/^这个实例单独设置了 ([\d.]+ GB) 内存，默认设置仍为「自定义」。$/, '這個實例單獨設定了 $1 記憶體，預設仍為「自訂」。', 'This instance has its own $1 memory setting. The default is still Custom.'],
  [/^基础版本：(.+)$/, '基礎版本：$1', 'Base version: $1'],
  [/^加载器：(.+)$/, '載入器：$1', 'Loader: $1'],
  [/^· 需要 Java (\d+)\+$/, '· 需要 Java $1+', '· Requires Java $1+'],
  [/^(.+) · 已安装实例，点击查看详情或启动游戏。$/, '$1 · 已安裝，點選查看詳情或啟動遊戲。', '$1 · Installed. Click to view details or play.'],
  [/^Windows 正式版 · (.+) · 已安装基岩版，点击查看详情。$/, 'Windows 正式版 · $1 · 已安裝基岩版，點選查看詳情。', 'Windows · $1 · Bedrock installed. Click for details.'],
  [/^分配后预计剩余 ([\d.]+ GB)$/, '分配後預計剩餘 $1', 'Estimated free: $1'],
  [/^显存 ([\d.]+ [GM]B)$/, '顯示記憶體 $1', 'VRAM: $1'],
  [/^启动时检测到：Java ([\w.+-]+)$/, '啟動時偵測到：Java $1', 'Detected at startup: Java $1'],
  [/^(\d{4})年(\d+)月(\d+)日$/, '$1年$2月$3日', '$1-$2-$3'],
  [/^本地时间 · (UTC.+)$/, '本機時間 · $1', 'Local time · $1'],
];

// Only for the confirmation body. Match whole prompts, leaving interpolated
// paths, names and diagnostic lines untouched, even when they look like UI copy.
const confirmationPatterns = [
  [/^正在检查 (.+)。请按 Windows 提示确认管理员权限。关闭这个窗口不会停止检查。$/,
    '正在檢查 $1。請依 Windows 提示確認系統管理員權限。關閉這個視窗不會停止檢查。',
    'Checking $1. Approve the Windows administrator prompt. Closing this window will not stop the check.'],
  [/^基岩版现在已经安装在 (.+)，要现在移动到 (.+) 吗？\n移动通常需要几分钟，这段时间请不要打开游戏。$/,
    '基岩版目前安裝在 $1，要移到 $2 嗎？\n移動通常需要幾分鐘，這段時間請不要開啟遊戲。',
    'Move Bedrock from $1 to $2 now?\nThis usually takes a few minutes. Keep the game closed until the move finishes.'],
  [/^确定删除「(.+)」？其中的实例会回到默认版本分组，游戏文件和存档不会被删除。$/,
    '確定刪除「$1」嗎？其中的實例會回到預設版本群組，不會刪除遊戲檔案或存檔。',
    'Delete “$1”? Its instances will return to the default version groups. Game files and saves will not be deleted.'],
  [/^确定删除「(.+)」的本地缓存？之后可以重新下载。$/,
    '確定刪除「$1」的本機快取嗎？之後可以重新下載。',
    'Delete the local cached copy of “$1”? You can download it again later.'],
  [/^Windows 会请求管理员确认，以便重新连接 (.+)。这个盘上安装的其他应用也会恢复访问。\n\n不会删除文件、修改文件夹权限、更改默认安装位置或移动游戏。$/,
    'Windows 會要求系統管理員確認，以便重新連接 $1。這個磁碟上安裝的其他應用程式也會恢復存取。\n\n不會刪除檔案、修改資料夾權限、變更預設安裝位置或移動遊戲。',
    'Windows needs administrator approval to reconnect $1. Other apps installed on this drive will also become available again.\n\nNo files will be deleted, folder permissions and the default installation location will not change, and the game will not be moved.'],
  [/^将「(.+)」及其 versions\\(.+) 目录从\n(.+)\n移动到\n(.+)？\n\n转移前请关闭游戏和存档编辑器。转移期间可以在“任务”页面查看进度。$/,
    '要將「$1」及其 versions\\$2 資料夾從\n$3\n移動至\n$4 嗎？\n\n移動前請關閉遊戲和存檔編輯器。可在「任務」頁面查看進度。',
    'Move “$1” and its versions\\$2 folder from\n$3\nto\n$4?\n\nClose the game and any world editors first. You can follow the move in Tasks.'],
  [/^确定删除预设「(.+)」吗？此操作不可撤销。$/,
    '確定刪除預設檔「$1」嗎？此操作無法復原。',
    'Delete the preset “$1”? This cannot be undone.'],
  [/^确定删除「(.+)」吗？已应用时生成的原文件备份不会删除。$/,
    '確定刪除「$1」嗎？套用時建立的原始檔案備份會保留。',
    'Delete “$1”? Backups of the original files made when applying this preset will be kept.'],
  [/^将用当前勾选的 (\d+) 个配置文件替换「(.+)」中的内容。旧预设在新内容成功写入前会保留。$/,
    '要用勾選的 $1 個設定檔取代「$2」的內容嗎？成功寫入新內容前會保留舊預設檔。',
    'Replace the contents of “$2” with the selected configuration files ($1)? The old preset will be kept until the new files are saved successfully.'],
  [/^确定删除「(.+)」吗？此操作不可撤销。$/,
    '確定刪除「$1」嗎？此操作無法復原。',
    'Delete “$1”? This cannot be undone.'],
  [/^确定删除 Java (\d+|\?) 吗？将删除此运行时目录：\n(.+)\n仅删除盘符根目录下 PeacefulEcoLauncher 文件夹内的这个运行时；其他 Java 不受影响。$/,
    '確定刪除 Java $1 嗎？將刪除此執行環境資料夾：\n$2\n只會刪除磁碟根目錄下 PeacefulEcoLauncher 資料夾中的這個執行環境，其他 Java 不受影響。',
    'Delete Java $1? This removes the following runtime folder:\n$2\nOnly this runtime in the PeacefulEcoLauncher folder at the root of the drive will be removed. Other Java installations will not be affected.'],
  [/^只解除启动器与「(.+)」的关联，不会删除里面的游戏文件。$/,
    '只會解除啟動器與「$1」的關聯，不會刪除裡面的遊戲檔案。',
    'Unlink “$1” from the launcher? Game files in this folder will not be deleted.'],
  [/^已清理 (\d+) 项下载缓存$/, '已清理 $1 項下載快取', 'Download cache entries cleared: $1'],
  [/^将删除选中的 (\d+) 个文件夹（约 ([\d.]+ [KMG]?B)）。PEL 无法恢复里面的测试文件和日志。游戏、存档和其他临时文件不受影响。$/,
    '將刪除選取的 $1 個資料夾（約 $2）。PEL 無法復原裡面的測試檔案和記錄。遊戲、存檔和其他暫存檔不受影響。',
    'Delete the selected folders ($1, about $2 in total)? PEL cannot restore their test files or logs. Games, saves and other temporary files will not be affected.'],
  [/^确定从 Windows 卸载本机已安装的 Minecraft 基岩版 (.+) 吗？此操作不会删除 PEL 下载缓存；游戏存档和设置由 Windows\/游戏管理，卸载前请先确认重要数据已备份。$/,
    '確定從 Windows 解除安裝 Minecraft 基岩版 $1 嗎？不會刪除 PEL 下載快取。存檔和設定由 Windows 或遊戲管理。解除安裝前請確認重要資料已備份。',
    'Uninstall Minecraft Bedrock $1 from Windows? The PEL download cache will be kept. Windows and the game manage saves and settings. Make sure your important data is backed up before uninstalling.'],
];

function confirmationCopy(key, index) {
  for (const [pattern, tw, en] of confirmationPatterns) {
    if (pattern.test(key)) return key.replace(pattern, index === 0 ? tw : en);
  }
  const tw = index === 0;
  let m;
  if ((m = /^将重命名 (\d+) 个 JAR 文件：\n\n([\s\S]+)\n\n只会在当前实例 mods 文件夹内添加 \[中文名\] 前缀，不修改 JAR 内容。游戏运行期间不能应用；可随时恢复原始文件名。$/.exec(key))) {
    // Only the section headers are launcher copy. Never scan names or skip
    // reasons for words to translate, even if a report exceeds 512 characters.
    const sections = m[2].split('\n\n');
    const sample = sections.shift().replace(/\n……另有 (\d+) 个文件$/, tw ? '\n……另有 $1 個檔案' : '\n…and $1 more files');
    const lines = [tw ? '將重新命名 ' + m[1] + ' 個 JAR 檔案：' : 'JAR files to rename: ' + m[1], sample];
    const machine = /^其中 (\d+) 个使用机器翻译，可能不准确且不代表官方译名；其余使用本地译名或你自定义的译名。$/.exec(sections[0]);
    if (machine) {
      sections.shift();
      lines.push(tw ? '其中 ' + machine[1] + ' 個使用機器翻譯，可能不準確，也不代表官方譯名。其餘使用本機或自訂譯名。'
        : 'Files using machine translation: ' + machine[1] + '. These names may be inaccurate and are not official. The rest use local or custom translations.');
    }
    if (sections.length) lines.push(sections.join('\n\n').replace(/^跳过 (\d+) 个文件(?:：|(?=\n|$))/, tw ? '略過 $1 個檔案' : 'Skipped files: $1'));
    lines.push(tw ? '只會在目前實例的 mods 資料夾內為檔名加上 [中文名] 前綴，不會變更 JAR 內容。遊戲執行時無法套用，之後可隨時還原原始檔名。'
      : 'PEL will add a [Chinese name] prefix only to filenames in this instance’s mods folder. JAR contents will not change. Close the game first. You can restore the original names later.');
    return lines.join('\n\n');
  }
  if ((m = /^将(启用|禁用)选中的 (\d+) 个模组？只会切换文件名，不会删除文件；变更会在游戏下次启动时生效。$/.exec(key))) {
    const action = messages.get(m[1])[index];
    return tw ? action + '選取的 ' + m[2] + ' 個模組嗎？只會重新命名檔案，不會刪除。下次啟動遊戲時生效。'
      : action + ' the selected mods (' + m[2] + ')? Files will only be renamed, not deleted. Changes take effect the next time you start the game.';
  }
  if ((m = /^将 Minecraft 基岩版安装或更新到 (.+)。\n安装期间请保持启动器打开，并关闭正在运行的 Minecraft。现有存档与设置会保留。(?:\n游戏会安装到：(.+))?$/.exec(key)))
    return tw ? '將 Minecraft 基岩版安裝或更新至 ' + m[1] + '。\n安裝期間請保持啟動器開啟，並關閉執行中的 Minecraft。會保留現有存檔和設定。' + (m[2] ? '\n安裝位置：' + m[2] : '')
      : 'Install or update Minecraft Bedrock to ' + m[1] + '?\nKeep the launcher open and close Minecraft during installation. Your existing saves and settings will be kept.' + (m[2] ? '\nInstall location: ' + m[2] : '');
  if ((m = /^(Windows 报告 Gaming Services 注册异常。)?PEL 将通过 WinGet 从 Microsoft Store 安装或更新 Gaming Services 并接受相关协议，验证组件后再继续安装游戏。$/.exec(key)))
    return tw ? (m[1] ? 'Windows 回報 Gaming Services 註冊異常。' : '') + 'PEL 將透過 WinGet 從 Microsoft Store 安裝或更新 Gaming Services 並接受相關合約，驗證元件後再繼續安裝遊戲。'
      : (m[1] ? 'Windows reported a Gaming Services registration problem. ' : '') + 'PEL will use WinGet to install or update Gaming Services from Microsoft Store and accept the related agreements. PEL will verify the component before continuing the game installation.';
  if (/^(?:将「.+」应用到「.+」。|将应用到 \d+ 个实例。)/.test(key) && key.includes('\n\n只覆盖预设中的 ')) {
    return key.split('\n').map(line => {
      if ((m = /^将「(.+)」应用到「(.+)」。$/.exec(line)))
        return tw ? '將「' + m[1] + '」套用至「' + m[2] + '」。' : 'Apply “' + m[1] + '” to “' + m[2] + '”?';
      if ((m = /^将应用到 (\d+) 个实例。正在运行、不兼容或还不能确定是否兼容的实例会跳过。$/.exec(line)))
        return tw ? '找到 ' + m[1] + ' 個相容的目標實例。將略過不相容、執行中或無法確認相容性的實例。'
          : 'Compatible instances: ' + m[1] + '. Running or incompatible instances and those with unknown compatibility will be skipped.';
      if (line === '兼容性风险：') return tw ? '相容性風險：' : 'Compatibility risks:';
      if (line === '游戏、加载器和相关模组的版本都与预设一致。')
        return tw ? '已檢查 Minecraft、載入器與預設檔涉及的模組，未發現版本差異。' : 'Minecraft, the loader and all mods in the preset have matching versions.';
      if ((m = /^只覆盖预设中的 (\d+) 个配置文件，不改动其他文件。请先关闭游戏。PEL 会先备份原文件，如果替换失败，会尝试恢复原文件。$/.exec(line)))
        return tw ? '會覆寫預設檔列出的 ' + m[1] + ' 個設定檔，其他 config 檔案不會被刪除或修改。會先備份原始檔案，寫入失敗時會嘗試回復。遊戲執行中禁止覆寫。'
          : 'Only the listed configuration files (' + m[1] + ') will be overwritten. Other config files will not be changed or deleted. Originals will be backed up first. PEL will try to roll back if writing fails. Files cannot be overwritten while the game is running.';
      if ((m = /^你手动勾选的文件中，有 (\d+) 个无法确认属于哪个模组。请确认用途后再继续。$/.exec(line)))
        return tw ? '預設檔包含 ' + m[1] + ' 個未辨識的設定檔。這些是你先前手動選取的檔案，請確認用途後再繼續。'
          : 'Unrecognized files: ' + m[1] + '. You selected these manually. Check what they do before continuing.';
      if ((m = /^将跳过 (\d+) 个实例：$/.exec(line))) return tw ? '將略過 ' + m[1] + ' 個實例：' : 'Instances to skip: ' + m[1];
      if ((m = /^…另有 (\d+) 个$/.exec(line))) return tw ? '…另有 ' + m[1] + ' 個' : '…and ' + m[1] + ' more';
      return line;
    }).join('\n');
  }
}

// Resolve the fixed parts of composite UI labels, not words inside user data.
function composite(key, index, element) {
  const label = value => messages.get(value)?.[index] ?? value;
  const tw = index === 0;
  let m;
  if (element?.id === 'modCartStatus' && (m = /^(.+) · (\d+) 秒 · 尚未安装$/.exec(key))) {
    const phase = translate(m[1]);
    return phase + (tw ? ' · ' + m[2] + ' 秒 · 尚未安裝' : ' · ' + m[2] + 's · Not installed yet');
  }
  if (element?.matches('.home-playlist-download') && (m = /^(删除本地缓存|下载并缓存|正在处理)：(.+)$/.exec(key)))
    return label(m[1]) + (tw ? '：' : ': ') + m[2];
  if ((m = /^存档：(.+)$/.exec(key)) && element?.closest('#resourceSaveTargetRow, #resourceSaveTargetOptions'))
    return (tw ? '存檔：' : 'World: ') + m[1];
  if (element?.id === 'resourceInlineLocationText' && key.startsWith('所选游戏实例 / '))
    return (tw ? '所選遊戲實例' : 'Selected instance') + key.slice('所选游戏实例'.length);
  if (element?.matches('#resourceDetailPickerHint, #resourceVersionList .resource-version-row.readonly small')) {
    if ((m = /^未找到适用于 Minecraft (.+) 的模组文件。\n请更换目标游戏实例或选择其他模组。$/.exec(key)))
      return tw ? `找不到適用於 Minecraft ${m[1]} 的模組檔案。\n請更換目標遊戲實例或選擇其他模組。`
        : `No mod files found for Minecraft ${m[1]}.\nTry a different instance or mod.`;
    if ((m = /^未找到适用于 Minecraft (.+) 的(光影|资源包|数据包|地图)文件。\n请更换游戏版本或选择其他\2。$/.exec(key))) {
      const kind = tw ? label(m[2]) : { 光影: 'shader', 资源包: 'resource pack', 数据包: 'data pack', 地图: 'map' }[m[2]];
      return tw ? `找不到適用於 Minecraft ${m[1]} 的${kind}檔案。\n請更換遊戲版本或選擇其他${kind}。`
        : `No ${kind} files found for Minecraft ${m[1]}.\nTry a different version or ${kind === 'shader' ? 'shader pack' : kind}.`;
    }
  }
  if (element?.id === 'resourceDetailPickerHint' && (m = /^(\d+) 个文件版本 · 当前 (.+) · 旧版 Forge 候选，请核对文件说明$/.exec(key)))
    return tw ? m[1] + ' 個檔案版本 · 目前 ' + m[2] + ' · 舊版 Forge 候選，請核對檔案說明'
      : 'File versions: ' + m[1] + ' · Selected: ' + m[2] + ' · Possible legacy Forge match. Check the file description.';
  if (element?.matches('.player-data-intro') && (m = /^(.+) · 找到 (\d+) 份玩家身份( · 主玩家身份未能确认)?$/.exec(key)))
    return m[1] + (tw ? ' · 找到 ' + m[2] + ' 份玩家身分' + (m[3] ? ' · 無法確認主玩家身分' : '')
      : ' · Player identities found: ' + m[2] + (m[3] ? ' · Main player not identified' : ''));
  if (element?.matches('.player-data-advanced li') && (m = /^(备份编号|迁移来源|迁移目标)：(.+)$/.exec(key)))
    return { 备份编号: ['備份編號：', 'Backup ID: '], 迁移来源: ['移轉來源：', 'Migration source: '], 迁移目标: ['移轉目標：', 'Migration target: '] }[m[1]][index] + m[2];
  if (element?.id === 'skinAccountName' && (m = /^(.+) · (正版账号|离线账号|第三方账号)$/.exec(key)))
    return m[1] + ' · ' + label(m[2]);
  if (element?.id === 'modalText' && /^(玩家名|当前玩家 UUID|原玩家)：/.test(key)) {
    // Translate known labels only. A player name or an ID can itself look like a UI phrase.
    return key.split('\n').map(line => {
      const field = /^(玩家名|类型|账号标识|玩家 UUID|最近登录|状态|当前玩家 UUID|原始历史值|原玩家|新玩家)：(.*)$/.exec(line);
      if (!field) return label(line);
      const [, title, value] = field;
      let text = value;
      if (['类型', '最近登录', '状态'].includes(title) ||
          (title.endsWith('UUID') && value === '未知') || (title === '原始历史值' && value === '无记录'))
        text = label(value);
      if (title === '原玩家')
        text = value.replace(/ · UUID 未知或无效（存储值：(.+)）$/, tw ? ' · UUID 未知或無效（儲存值：$1）' : ' · Unknown or invalid UUID (stored value: $1)');
      return label(title + '：') + text;
    }).join('\n');
  }
  if (element?.id === 'toastText') {
    if ((m = /^资源搜索失败：([\s\S]+)$/.exec(key)))
      return label('资源搜索失败') + (tw ? '：' : ': ') + m[1];
    if ((m = /^已收藏(.+)$/.exec(key)) && messages.has(m[1]))
      return tw ? '已收藏' + label(m[1]) : 'Added to favorites · ' + label(m[1]);
    if ((m = /^已(?:从收藏(.+)中移除|移除收藏(.+))$/.exec(key)) && messages.has(m[1] || m[2]))
      return (tw ? '已從收藏移除 · ' : 'Removed from favorites · ') + label(m[1] || m[2]);
  }
  if (element?.matches('.resource-favorite-toggle') && (m = /^取消收藏(.+)$/.exec(key)) && messages.has(m[1]))
    return tw ? '取消收藏' + label(m[1]) : 'Remove from favorites';
  if ((m = /^匹配的(模组|光影|资源包)都已在购物车中$/.exec(key)))
    return tw ? '符合的' + label(m[1]) + '都已在購物車中' : 'All matching ' + label(m[1]).toLowerCase() + ' are already in the cart.';
  if ((m = /^已将 (\d+) 个(模组|光影|资源包)加入购物车$/.exec(key)))
    return tw ? '已將 ' + m[1] + ' 個' + label(m[2]) + '加入購物車' : label(m[2]) + ' added to cart: ' + m[1];
  if (element?.id?.startsWith('modFavorites')) {
    if ((m = /^(打开收藏|关闭收藏|搜索收藏的|收藏)(.+)$/.exec(key)) && messages.has(m[2])) {
      const action = { 打开收藏: ['開啟收藏', 'Open favorite '], 关闭收藏: ['關閉收藏', 'Close favorite '],
        搜索收藏的: ['搜尋收藏的', 'Search favorite '], 收藏: ['收藏', 'Favorite '] }[m[1]];
      return action[index] + label(m[2]).toLowerCase();
    }
    if ((m = /^☆ 收藏(.+)（(\d+)）$/.exec(key)) && messages.has(m[1]))
      return tw ? '☆ 收藏' + label(m[1]) + '（' + m[2] + '）' : '☆ ' + label(m[1]) + ' (' + m[2] + ')';
    if ((m = /^((?:\d+ \/ )?\d+) 个(.+)$/.exec(key)) && messages.has(m[2]))
      return tw ? m[1] + ' 個' + label(m[2]) : label(m[2]) + ': ' + m[1];
    if ((m = /^没有找到匹配的收藏(.+)。$/.exec(key)) && messages.has(m[1]))
      return tw ? '找不到符合的收藏' + label(m[1]) + '。' : 'No matching favorite ' + label(m[1]).toLowerCase() + '.';
    if ((m = /^还没有收藏(.+)。浏览\1时点击☆即可收藏。$/.exec(key)) && messages.has(m[1]))
      return tw ? '還沒有收藏' + label(m[1]) + '。瀏覽時點選☆即可收藏。' : 'No favorite ' + label(m[1]).toLowerCase() + ' yet. Click ☆ while browsing to save one.';
  }
  if (element?.id === 'modalText' && (m = /^将「(.+)」应用到(.+)。不只键位，画面、声音、语言等设置也会一起替换。PEL 会先备份每个版本的 options\.txt，再覆盖整个文件。$/.exec(key))) {
    const all = /^全部 (\d+) 个已安装版本（相同游戏目录只处理一次）$/.exec(m[2]);
    const target = all ? (tw ? '全部 ' + all[1] + ' 個已安裝版本（相同遊戲目錄只處理一次）'
      : 'all ' + all[1] + ' installed versions (each game folder is processed once)') : m[2];
    return tw
      ? '將「' + m[1] + '」套用至' + target + '。這會覆寫整份 options.txt，包含畫面、音效、語言等遊戲設定。每個目標原有的 options.txt 都會先自動備份。'
      : 'Apply “' + m[1] + '” to ' + target + '? This replaces the entire options.txt file, including graphics, sound and language settings. Each existing options.txt file will be backed up first.';
  }
  // An optional Quark receipt precedes the verified release name and next step.
  if ((m = /^([^。]+。)?([^。]+) 已通过校验，(正在准备自动重启安装|可重启安装)$/.exec(key)) &&
      (!m[1] || messages.has(m[1]))) {
    const receipt = m[1] ? label(m[1]) + (tw ? '' : ' ') : '';
    const auto = m[3] === '正在准备自动重启安装';
    return receipt + m[2] + (tw
      ? (auto ? ' 已通過驗證，正在準備自動重新啟動並安裝。' : ' 已通過驗證，可重新啟動並安裝。')
      : (auto ? ' verified. Preparing to restart and install automatically.' : ' verified. Restart to install.'));
  }
  if (element?.matches('.manage-main small') && (m = /^(.+ · )(用户自定义|本地译名库|模组元数据)$/.exec(key)))
    return m[1] + label(m[2]);
  if (element?.id === 'resourceModalMeta' && (m = /^by (.+) · (.+) 次下载( · PEL 简介| · 已自动翻译)?$/.exec(key)))
    return 'by ' + (m[1] === '资源作者' ? label(m[1]) : m[1]) + ' · ' + m[2] +
      (tw ? ' 次下載' + (m[3] ? (m[3] === ' · PEL 简介' ? ' · PEL 簡介' : ' · 已自動翻譯') : '') : ' downloads');
  if ((m = /^约 (\d+ .+)$/.exec(key))) return (tw ? '約 ' : '~') + translate(m[1]);
  if ((m = /^拖入(.+) · 支持多选 · (.+)$/.exec(key)))
    return (tw ? '拖入' : 'Drop ') + label(m[1]) + (tw ? ' · 支援多選 · ' : ' · Multiple files supported · ') + label(m[2]);
  if ((m = /^当前：(.+主题)（点击切换到(.+主题)）$/.exec(key)))
    return tw ? '目前：'+label(m[1])+'（點選切換至'+label(m[2])+'）'
      : 'Current: '+label(m[1])+' (switch to '+label(m[2])+')';
  if ((m = /^(已切换到|切换到)(.+主题)$/.exec(key)))
    return (m[1] === '已切换到' ? (tw ? '已切換至' : 'Switched to ') : (tw ? '切換至' : 'Switch to ')) + label(m[2]);
  if ((m = /^(.+) · 版本需要 (.+)$/.exec(key)))
    return label(m[1]) + (tw ? ' · 版本需要 ' : ' · Requires ') + label(m[2]);
  if ((m = /^正在读取 (.+管理)…$/.exec(key)))
    return (tw ? '正在讀取 ' : 'Loading ') + label(m[1]) + '…';
  if (element?.id === 'firstRunDirectoryStatus' && (m = /^导入失败：([\s\S]+)$/.exec(key)))
    return label('导入失败：') + (tw ? '' : ' ') + label(m[1]);
  if ((m = /^失败：(.+)$/.exec(key))) return (tw ? '失敗：' : 'Failed: ') + label(m[1]);
  if (element?.id === 'resourceFilterSummary' && key.startsWith('版本：')) {
    const labels = tw ? ['版本','載入器','模組類型','排序'] : ['Version','Loader','Category','Sort'];
    return key.split(' · ').map(part => {
      const [name, value] = part.split('：');
      const i = ['版本','加载器','模组类型','排序'].indexOf(name);
      return i < 0 ? part : labels[i] + (tw ? '：' : ': ') + label(value);
    }).join(' · ');
  }
  if (element?.id === 'taskPhase' && /^(安装到系统|移动安装位置) · /.test(key)) return key.split(' · ').map(label).join(' · ');
  if (element?.matches('.bedrock-progress-label span') && key.includes(' · ')) {
    return key.split(' · ').map(part => part.startsWith('已用时间 ')
      ? label('已用时间') + ' ' + translate(part.slice(5)) : translate(part)).join(' · ');
  }
  if (element?.matches('.task-history-main small')) return key.split(' · ').map(part => translate(part)).join(' · ');
  if (element?.matches('#taskName,.home-game-card,.mod-favorite-remove,.mod-cart-remove') &&
      (m = /^(安装|变更|转移|卸载|移动|删除|打开|移除收藏|移除) (.+)$/.exec(key)))
    return label(m[1]) + ' ' + m[2];
}

function translate(source, element) {
  if (language === 'zh-CN') return source;
  const key = source.trim();
  const index = language === 'zh-TW' ? 0 : 1;
  if (element?.id === 'modalText') {
    const copy = confirmationCopy(key, index);
    if (copy) return source.replace(key, () => copy);
    if (source.length > 512) return source;
  }
  let result = messages.get(key)?.[index];
  // Translate the fixed chip fields before the generic "Mod · …" rule.
  // Versions, loader IDs and third-party source names are not UI labels.
  if (!result && element?.id === 'resourceTypeHint' && key.includes(' · ')) {
    const parts = key.split(' · ');
    const server = parts[0] === '服务器';
    result = parts.map((part, i) => {
      const fixed = server ? (i === 1 || (i === 2 && part === '多源目录'))
        : (i === 1 && part === '不限版本') || (i === 2 && part === '不限加载器');
      return i === 0 || fixed ? messages.get(part)?.[index] ?? part : part;
    }).join(' · ');
  }
  // The sidebar keeps the count visible and hides just the unit in compact mode.
  if (language === 'en-US' && key === '个实例' && element?.previousSibling?.nodeValue === '1')
    result = 'instance';
  if (!result) {
    for (const rule of patterns) {
      if (!rule[0].test(key)) continue;
      result = key.replace(rule[0], rule[index + 1]);
      break;
    }
  }
  result ??= composite(key, index, element);
  return result ? source.replace(key, () => result) : source;
}

// The launcher renders many views lazily and replaces text in place.
// Remember each source only while its translated value is still displayed.
const originals = new WeakMap();
const attributes = ['title', 'placeholder', 'aria-label', 'aria-description', 'aria-valuetext', 'alt'];
const taskProgressMessages = new Set([
  '正在检查资源文件', '下载游戏资源', '下载资源文件', '下载游戏文件', '检查游戏文件',
  '检查版本文件', '检查 Java', '下载加载器文件', '解压原生库', '获取版本清单', '写入版本清单',
]);
const excluded = [
  'script', 'style', '[translate="no"]', '[contenteditable]',
  '.library-item[data-id] b', '.library-folder-head strong', '.home-game-card[data-home-game-id] b',
  '.home-playlist-track-play b', '.home-playlist-album b', '#uuidField-backupOptions .cs-option-copy small',
  '.vs-path', '.mod-name-en', '#bedrockFileName', '[data-bedrock-file] b',
  '.account-row-name b', '.profile:not(.is-logged-out) #profName', 'option:not([value])',
  '#startupErrorText', '#homeOnlineNoticeSubject', '.server-resource-description',
  '.store-card .name', '.wiz-dir-option-copy', '.server-card-full>div',
  '.profile:not(.is-logged-out) #avatarText', '#homeDetail:not(.bedrock-detail) #heroTitle',
].join(',');

// This is intentionally an allowlist. Never run script conversion over the
// entire document: folders, paths, account names and log output are user data.
const traditionalText = [
  '[data-pel-copy]', '#heroDesc', '#paneNews .news-card p', '.bedrock-note-full',
  '.bedrock-news-title', '#launcherNotes li', '.mod-name-cn', '.mod-name-job-status',
  '.wiz-hint', '.mod-update-summary', '.resource-tag', '#modCartConfigHint', '#modCartStatus',
].join(',');

// Backup labels mix generated placeholders, arbitrary player names and IDs.
// Use the original route rather than splitting user data on arrows or dots.
function backupCopy(node, element, source) {
  if (language === 'zh-CN' || (!node.__backupRoute && !source.startsWith('备份 '))) return;
  const tw = language === 'zh-TW';
  const label = player => {
    if (player.literal) return player.name;
    if (player.name === '未识别玩家') return messages.get(player.name)[tw ? 0 : 1];
    return player.name.replace(/^历史玩家 /, tw ? '歷史玩家 ' : 'Previous player ');
  };
  const route = data => label(data.from) + ' → ' + label(data.to);
  if (node.__backupRoute) return node.__backupRoute.world + '\n' + route(node.__backupRoute);
  const match = /^备份 (\d+) · /.exec(source);
  if (!match || !element.matches('#uuidField-backup option, #uuidField-backupValue, [aria-controls="uuidField-backupOptions"], #uuidField-backupOptions [role="option"], #uuidField-backupOptions b')) return;
  const select = document.getElementById('uuidField-backup');
  const row = Number(match[1]) - 1;
  const data = select?.__backupChoices?.[row];
  const original = select?.options[row]?.dataset.label;
  if (!data || !original || !source.startsWith(original)) return;
  return (tw ? '備份 ' : 'Backup ') + match[1] + ' · ' + route(data) +
    (data.pending ? (tw ? '（未完成）' : ' (incomplete)') : '') + source.slice(original.length);
}

function localize(node, attr = '') {
  const value = attr ? node.getAttribute(attr) : node.data;
  const fields = originals.get(node);
  const last = fields?.get(attr);
  const source = last && last.display === value ? last.source : value;
  if (last && last.source !== source) fields.delete(attr);
  if (!source || (!/[\u3400-\u9fff]/.test(source) &&
      !(source === 'Fix：' && !attr && node.parentElement?.matches('#launcherNotes li')))) return;
  const element = attr ? node : node.parentElement;
  if (!element || element.closest(excluded)) return;
  if (attr === 'title' && element.hasAttribute('data-literal-title')) return;
  if (element.closest('.manage-main > b,.resource-card-title b') &&
      !element.matches('.mod-name-cn,.mod-translation-badge,.manage-disabled-tag')) return;
  if (!attr && element.closest('textarea,#accountThirdProfile,.task-history-path')) return;
  // Keep raw diagnostics and filenames intact, even if they match a short UI label.
  if (element.closest('#taskLog') && !taskProgressMessages.has(source.trim())) return;
  if (!attr && element.closest('pre') && !['请选择日志查看。', '暂无日志。', '此日志暂无内容。'].includes(source)
      && !(element.id === 'launcherLogPreview' && source.startsWith('读取失败：'))) return;
  // Retain hand-written labels. Longer articles are not UI label candidates.
  let display = backupCopy(node, element, source) ??
    (source.length <= 512 || element.id === 'modalText' ? translate(source, element) : source);
  if (language === 'zh-TW' && (!attr || (attr === 'title' && element.matches('.mod-cart-item-copy b'))) && display === source &&
      element.matches(traditionalText) && !messages.has(source.trim())) {
    display = traditionalCopy(source);
  }
  if (display === value) return;
  if (display === source) fields?.delete(attr);
  else {
    if (!fields) originals.set(node, new Map());
    originals.get(node).set(attr, { source, display });
  }
  if (attr) node.setAttribute(attr, display);
  else node.data = display;
}

function localizeTree(root) {
  if (root.nodeType === Node.TEXT_NODE) return localize(root);
  if (root.nodeType !== Node.ELEMENT_NODE) return;
  const walker = document.createTreeWalker(root, NodeFilter.SHOW_ELEMENT | NodeFilter.SHOW_TEXT);
  do {
    const node = walker.currentNode;
    if (node.nodeType === Node.TEXT_NODE) localize(node);
    else for (const attr of attributes) if (node.hasAttribute(attr)) localize(node, attr);
  } while (walker.nextNode());
}

const observer = new MutationObserver(records => {
  for (const record of records) {
    if (!record.target.isConnected) continue;
    if (record.type === 'childList') {
      for (const node of record.addedNodes) if (node.isConnected) localizeTree(node);
    } else localize(record.target, record.attributeName || '');
  }
});

function applyLanguage(code) {
  observer.disconnect();
  language = code;
  document.documentElement.lang = code;
  document.querySelectorAll('input[data-language]').forEach(input => { input.checked = input.value === code; });
  localizeTree(document.body);
  if (code !== 'zh-CN') observer.observe(document.body, {
    childList: true, subtree: true, characterData: true, attributeFilter: attributes,
  });
  // Custom selects copy their labels from native options, including after a rerender.
  document.querySelectorAll('select.cs-native').forEach(select => select.__csSync?.());
}

export function initLanguage() {
  let saved;
  try { saved = localStorage.getItem(storageKey); } catch { /* Storage may be disabled. */ }
  if (!languages.has(saved)) saved = window.__pelSavedLanguage;
  if (languages.has(saved) && saved !== language) applyLanguage(saved);
}

export function setLanguage(code) {
  if (!languages.has(code)) return false;
  applyLanguage(code);
  try {
    localStorage.setItem(storageKey, code);
    return true;
  } catch {
    return false;
  }
}
