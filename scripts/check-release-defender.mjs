// Standalone release test: needs Windows + Node but not the repository or npm packages.
// Never execute the candidate, change Defender preferences, or persist paths from the event log.
import { execFile } from 'node:child_process';
import { createHash, createPublicKey, verify, constants } from 'node:crypto';
import { existsSync, lstatSync, readFileSync, realpathSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';

const script = fileURLToPath(import.meta.url);
const root = path.resolve(path.dirname(script), '..');
const assetName = 'PeacefulEcoLauncher.exe';
const run = promisify(execFile);
export const signingModulus = 'tbcqT27J5ihOYOqD4bbq120QBM6zKhGngkF3XTWJ5QCJzamwzgNGmve8yNMLPifhv9qCfUh869yfdWMguwESCocWlkstYAcN/E5Xa5K0n0tHXRTZBwq/sp7CyGoKNd4ecnz4qLw/k2m1ZzrcCc4m9B0UwBLLNevz0UPKkByk33/2wuKr94F5JipszJ56RHU4emoOYJ7atYyTfjFr00MzpTDXyFnCdMNnAn++AgDp3Ew2LR5Ej7QO9LgaB1tiX99pyxa5LD30pXn2gbXC4l2CQ7N370PI3WbYqdS1kodvwE110e2coLeYZzfuP2bx/4jswzuCm7mMgKca09z58fN9g1wmfURgvtYmMZ29EJHmofRWgg56GodmiSbPi9TPjsOeLQ/HlQFx7YgjHDdqu+Lwk2Q9sP1rv9kDhriRv93VpkHIQRkLxvkgZ37BkFk1Z1yHY5lx+uZDHFmemexkW8a304Qz2yAxZqO1OyAeB3SuQMcuuPxRzVIy8K0GLavuAUMR';

export const manifestKey = createPublicKey({ format: 'jwk', key: {
  kty: 'RSA', n: Buffer.from(signingModulus, 'base64').toString('base64url'), e: 'AQAB'
} });

// Signature is the first field; remove only that field, never reserialize untrusted JSON.
export function verifyManifest(bytes, key = manifestKey) {
  if (bytes.length > 4 * 1024 * 1024) throw Error('更新清单过大。');
  const text = new TextDecoder('utf-8', { fatal: true, ignoreBOM: true }).decode(bytes);
  const match = /^\{\n  "signature": "([A-Za-z0-9+/]{512})",\n/.exec(text);
  if (!match) throw Error('缺少有效的更新清单签名。');
  const body = '{\n' + text.slice(match[0].length);
  if (!verify('sha256', Buffer.from('PEL:update-manifest:v1\n' + body), {
    key, padding: constants.RSA_PKCS1_PSS_PADDING, saltLength: 32
  }, Buffer.from(match[1], 'base64'))) throw Error('更新清单签名不匹配。');
  const doc = JSON.parse(body);
  if (Object.hasOwn(doc, 'signature') || !Array.isArray(doc.releases) || doc.releases.length !== 1)
    throw Error('更新清单结构无效。');
  releaseIdentity(doc);
  return doc;
}

export function releaseIdentity(manifest) {
  const release = manifest?.releases?.[0];
  const assets = Array.isArray(release?.assets) ? release.assets.filter(asset => asset?.name === assetName) : [];
  const asset = assets?.[0];
  if (manifest?.schemaVersion !== 1 || release?.draft !== false || assets.length !== 1 ||
      !/^v[0-9][\w.-]*$/.test(release.tag_name) ||
      asset.browser_download_url !== 'https://github.com/Xiu-Tian/Peaceful-Eco-Launcher/releases/download/' + release.tag_name + '/' + assetName ||
      !Number.isSafeInteger(asset.size) || asset.size < 1 || asset.size > 256 * 1024 * 1024 ||
      !/^sha256:[a-f0-9]{64}$/.test(asset.digest)) throw Error('更新清单中的发行文件信息无效。');
  return { tag: release.tag_name, size: asset.size, sha256: asset.digest.slice(7) };
}

export function verifyCandidate(file, expected) {
  if (!/\.exe$/i.test(file)) throw Error('请选择完整下载的 EXE，不接受浏览器临时文件。');
  const stat = lstatSync(file, { throwIfNoEntry: false });
  if (!stat?.isFile() || stat.size !== expected.size ||
      createHash('sha256').update(readFileSync(file)).digest('hex') !== expected.sha256) {
    throw Error('文件缺失、被隔离或与清单中的大小 / SHA-256 不一致。请检查保护历史记录和发布来源。');
  }
}

async function powershell(command, file) {
  if (process.platform !== 'win32') throw Error('需在启用 Microsoft Defender 的 Windows 测试机上运行。');
  const exe = path.join(process.env.SystemRoot, 'System32/WindowsPowerShell/v1.0/powershell.exe');
  const { stdout } = await run(exe, ['-NoProfile', '-NonInteractive', '-Command',
    "$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; " + command], {
    windowsHide: true, timeout: 180000, env: { ...process.env, PEL_SCAN_FILE: file },
  }).catch(() => {
    throw Error('无法完成 Defender 检查。请在有扫描和读取保护日志权限的 Windows 测试机上重试。');
  });
  return JSON.parse(stdout.trim());
}

const health = `
  $s = Get-MpComputerStatus
  [pscustomobject]@{
    active = ($s.AMRunningMode -eq 'Normal' -and $s.AMServiceEnabled -and
      $s.AntivirusEnabled -and $s.RealTimeProtectionEnabled)
    current = ($s.DefenderSignaturesOutOfDate -eq $false -and $s.AntivirusSignatureLastUpdated -and
      $s.AntivirusSignatureLastUpdated -ge (Get-Date).AddHours(-24) -and $s.AntivirusSignatureLastUpdated -le (Get-Date))
    signature = $s.AntivirusSignatureVersion
    engine = $s.AMEngineVersion
  } | ConvertTo-Json -Compress
`;

// A successful command can also mean that a threat was remediated. Require a
// fresh, completed scan of this exact path, not another scan's completion event.
const scan = String.raw`
  $log = 'Microsoft-Windows-Windows Defender/Operational'
  $file = $env:PEL_SCAN_FILE
  $cursor = (Get-WinEvent -LogName $log -MaxEvents 1).RecordId
  if (-not $cursor) { throw 'Defender log unavailable' }
  Start-MpScan -ScanType CustomScan -ScanPath $file | Out-Null
  $query = "*[System[EventRecordID > $cursor and (EventID=1000 or EventID=1001 or EventID=1002 or (EventID>=1006 and EventID<=1009) or (EventID>=1116 and EventID<=1119) or EventID=5001)]]"
  $until = [datetime]::UtcNow.AddSeconds(45)
  do {
    $events = @(Get-WinEvent -LogName $log -FilterXPath $query -Oldest -MaxEvents 128 -ErrorAction SilentlyContinue | ForEach-Object {
      $data = @{}
      foreach ($field in ([xml]$_.ToXml()).Event.EventData.Data) { $data[$field.Name] = $field.InnerText }
      $target = ([string]$data['Scan Resources']).Trim().TrimEnd(';').Trim('"') -replace '^file:_?', ''
      [pscustomobject]@{ id = $_.Id; scanId = $data['Scan ID']; target = ($target -eq $file) }
    })
    $started = @($events | Where-Object { $_.id -eq 1000 -and $_.target } | ForEach-Object { $_.scanId })
    $done = @($events | Where-Object { $_.id -gt 1002 -or ($_.id -gt 1000 -and $started -contains $_.scanId) })
    if ($done.Count -or $events.Count -ge 128) { break }
    Start-Sleep -Milliseconds 500
  } while ([datetime]::UtcNow -lt $until)
  ConvertTo-Json -InputObject $events -Compress
`;

export function verifyHealth(state) {
  if (state.active !== true) throw Error('Defender 未主动运行或实时防护未开启，不能认定通过。请换用受保护的 Windows 测试机。');
  if (state.current !== true || !state.signature || !state.engine)
    throw Error('无法确认 Defender 引擎和最近 24 小时的安全智能，请更新后重新验收。');
}

export function verifyScan(events) {
  if (!Array.isArray(events) || events.length >= 128) throw Error('无法核实完整的扫描记录。');
  let scanId;
  let completed = false;
  for (const event of events) {
    if (event.id === 5001) throw Error('扫描期间实时防护中断。');
    if (event.id >= 1006) throw Error('扫描期间有 Defender 告警，需先核对保护历史记录，不能直接认定为误报。');
    if (event.id === 1000 && event.target === true && event.scanId) {
      if (scanId) throw Error('同一文件有多次扫描，无法唯一确认结果。');
      scanId = event.scanId;
    }
    if (scanId && event.scanId === scanId) {
      if (event.id === 1002) throw Error('候选文件扫描已取消。');
      if (event.id === 1001) completed = true;
    }
  }
  if (!completed) throw Error('缺少与候选文件对应的 Defender 扫描完成记录。');
  return scanId;
}

const internetMark = `
  $zone = @(Get-Content -LiteralPath $env:PEL_SCAN_FILE -Stream Zone.Identifier -TotalCount 2 -ErrorAction SilentlyContinue)
  ConvertTo-Json -InputObject ([bool]($zone -match '^ZoneId=[34]$'))
`;

export async function inspectCandidate({ file, manifest, requireDownload, localBuild }, invoke = powershell, key = manifestKey) {
  const initial = readFileSync(manifest);
  const expected = releaseIdentity(verifyManifest(initial, key));
  verifyCandidate(file, expected);
  if (localBuild) verifyCandidate(localBuild, expected);
  const target = realpathSync(file);
  const before = await invoke(health, target);
  verifyHealth(before);
  const downloaded = await invoke(internetMark, target);
  if (requireDownload && downloaded !== true)
    throw Error('未确认 Internet 下载标记。请在保留下载来源标记的测试机上直接验收浏览器下载的原文件。');
  const scanId = verifyScan(await invoke(scan, target));
  const after = await invoke(health, target);
  verifyHealth(after);
  if (before.signature !== after.signature || before.engine !== after.engine)
    throw Error('检测期间引擎或安全智能发生变化，请重新验收。');
  verifyCandidate(file, expected);
  if (!initial.equals(readFileSync(manifest)) || realpathSync(file) !== target)
    throw Error('扫描期间发布清单或文件路径发生变化，请重新验收。');
  if (requireDownload && await invoke(internetMark, target) !== true)
    throw Error('扫描期间丢失下载来源标记，请重新验收。');
  if (localBuild) verifyCandidate(localBuild, expected);
  return { ...expected, downloaded, scanId, engine: after.engine,
    signature: after.signature, checkedAt: new Date().toISOString() };
}

async function main(args) {
  const release = args[0] === '--release';
  if (release) args.shift();
  if ((release && (!args[0] || args.length !== 1)) || args.length > 2)
    throw Error('发版验收需要浏览器实际下载的 EXE 路径，不能用本地构建代替。');
  const localBuild = path.join(root, 'build', assetName);
  const result = await inspectCandidate({
    file: path.resolve(args[0] || localBuild),
    manifest: path.resolve(args[1] || path.join(root, 'assets/update-manifest.json')),
    requireDownload: Boolean(args[0]),
    localBuild: release ? localBuild : null,
  });
  console.log(result.downloaded ? '本次下载样本扫描未发现威胁。' : '本地 EXE 扫描未发现威胁，尚未验收浏览器下载。');
  console.log(JSON.stringify(result, null, 2));
}

if (process.argv[1] && existsSync(process.argv[1]) && path.relative(realpathSync(process.argv[1]), script) === '') {
  main(process.argv.slice(2)).catch(error => {
    console.error('停止发布：' + (error.code ? '无法读取验收文件，请检查文件路径、权限及隔离记录。' : error.message));
    process.exitCode = 1;
  });
}
