#!/usr/bin/env node
/*
 * Production smoke E2E: drives the built release/KeyCoffer/KeyCoffer.exe (native host + real C# Core)
 * in a hidden window through WebView2 CDP, then reads zero-zone data back with the bundled CLI.
 * All real user directories are isolated via env vars; every credential here is fictional test data.
 *
 * Requires: release/KeyCoffer (run scripts/package-release.ps1) and `npm install --no-save playwright-core` (or global).
 * Usage: node tests/production-e2e.cjs
 */
'use strict';
const fs = require('fs');
const path = require('path');
const crypto = require('crypto');
const { spawnSync } = require('child_process');
const { chromium } = require('playwright-core');

const ROOT = path.resolve(__dirname, '..');
const EXE = process.env.KEYCOFFER_EXE || path.join(ROOT, 'release', 'KeyCoffer', 'KeyCoffer.exe');
const CLI = process.env.KEYCOFFER_CLI || path.join(ROOT, 'release', 'KeyCoffer', 'cli', 'keycoffer.cmd');
const RUN_HOST = path.join(ROOT, 'tests', 'ui', 'run-host.ps1');
const STAMP = new Date().toISOString().replace(/[-:T]/g, '').slice(0, 14);
const BASE = path.join(process.env.KEYCOFFER_E2E_OUT || path.join(ROOT, 'tests', '.artifacts'), `prod-e2e-${STAMP}`);
const RUN = path.join(BASE, 'run');
const DATA = path.join(RUN, 'data');
const BACKUPS = path.join(RUN, 'backup');
const SHOTS = path.join(BASE, 'screenshots');
const PORT = 9351;
fs.mkdirSync(BASE, { recursive: true });
fs.mkdirSync(SHOTS, { recursive: true });

const P1 = 'Prod-Vault-Master-P1!2026';
const P2 = 'Prod-Vault-Master-P2!2026';
const Z1 = { title: '星图演示邮箱', username: 'zero_demo@example.invalid', password: 'Demo#Zero-P1-2026x', url: 'https://zero.demo.invalid', notes: '仅E2E测试的虚构凭据' };
const Z1_EDIT = '星图演示邮箱·已编辑';
const Z2 = { title: '托管区临时凭据', username: 'zero_temp', password: 'Demo#Zero-Del-2026x', url: '', notes: '' };
const Z3 = { title: '托管区回滚项', username: 'zero_backup', password: 'Demo#Zero-Rb-2026x', url: '', notes: '' };
const S1 = { title: '我的私人邮箱', username: 'self.demo@example.invalid', password: 'Demo#Self-P1-2026x', url: 'https://mail.demo.invalid', notes: '仅E2E测试的虚构凭据' };
const S1_EDIT = '我的私人邮箱·已编辑';
const S1_TEMP = '我的私人邮箱·临时改动';

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const results = [];
const consoleErrors = [];
const screenshots = [];
let win = null;
let browser = null;
let pid = 0;
function check(name, cond, detail) {
  const rec = { name, pass: !!cond, detail: detail === undefined ? '' : String(detail).slice(0, 260) };
  results.push(rec);
  console.log((rec.pass ? 'PASS ' : 'FAIL ') + name + (rec.detail ? '  | ' + rec.detail : ''));
  return !!cond;
}
async function waitUntil(fn, desc, timeout = 20000) {
  const end = Date.now() + timeout;
  let last;
  while (Date.now() < end) {
    try { last = await fn(); if (last) return last; } catch (e) { last = e.message; }
    await sleep(100);
  }
  throw new Error(`WAIT 超时: ${desc} (${String(last)})`);
}
const $ = (id) => win.locator(`[data-testid="${id}"]`);
async function expectVisible(id, timeout = 15000) { await win.waitForSelector(`[data-testid="${id}"]`, { state: 'visible', timeout }); }
async function expectHidden(id, timeout = 15000) { await win.waitForSelector(`[data-testid="${id}"]`, { state: 'hidden', timeout }); }
async function unlockWith(p) { await $('unlock-password').fill(p); await $('unlock-submit').click(); }
async function expectUnlocked() {
  await expectVisible('add-entry', 25000);
  await waitUntil(async () => (await $('unlock-password').count()) === 0 || !(await $('unlock-password').first().isVisible()), '已离开锁屏');
}
async function expectUnlockError() { await expectVisible('unlock-error', 15000); check('错误主密码显示校验错误', ((await $('unlock-error').innerText()) || '').trim().length > 0); }
async function lockNow() { await $('lock-button').click(); await expectVisible('unlock-password', 15000); }
async function toastText() { return win.locator('#toast-root').innerText().catch(() => ''); }
async function expectToast(s, timeout = 30000) { await waitUntil(async () => (await toastText()).includes(s), `toast 包含「${s}」`, timeout); }
async function waitNoToast() {
  try { await waitUntil(async () => ((await toastText()) || '').trim() === '' || (await win.locator('[data-testid="toast"]').count()) === 0, 'toast 消失', 15000); } catch (_e) {}
  await sleep(250);
}
async function shot(name) { await win.screenshot({ path: path.join(SHOTS, name), timeout: 15000 }); screenshots.push(name); }
function walk(dir) {
  if (!fs.existsSync(dir)) return [];
  const out = [];
  for (const e of fs.readdirSync(dir, { withFileTypes: true })) { const p = path.join(dir, e.name); if (e.isDirectory()) out.push(...walk(p)); else out.push(p); }
  return out;
}
const zvb = (dir) => walk(dir).filter((p) => p.endsWith('.zvb')).sort();
function apiBackups() { return win.evaluate(async () => { const r = await window.vaultAPI.listBackups(); if (!r || r.ok !== true) throw new Error('listBackups failed'); return r.backups; }); }
async function expectRetention() {
  await waitUntil(async () => {
    const b = await apiBackups(); const z = zvb(path.join(BACKUPS, 'zero')).length; const s = zvb(path.join(BACKUPS, 'self')).length;
    return b.length === z + s && z <= 3 && s <= 3 && z >= 1 && s >= 1;
  }, '备份列表/磁盘一致且每区 1..3 份', 25000);
  const b = await apiBackups(); const z = zvb(path.join(BACKUPS, 'zero')).length; const s = zvb(path.join(BACKUPS, 'self')).length;
  if (b.length !== z + s || z > 3 || s > 3) throw new Error(`保留策略异常 zero=${z} self=${s} api=${b.length}`);
  return { b, z, s };
}
async function rowTitles() { return $('entry-row').evaluateAll((els) => els.map((el) => (el.querySelector('.entry-title') || {}).textContent || '')); }
async function waitRowTitles(expected, desc) {
  await waitUntil(async () => { const t = await rowTitles(); return t.length === expected.length && t.every((x, i) => x === expected[i]); }, `${desc || '列表'} = ${JSON.stringify(expected)}`);
}
async function switchCategory(cat) {
  await $(`category-${cat}`).click();
  await waitUntil(async () => (await $(`category-${cat}`).getAttribute('aria-pressed')) === 'true', `切到 ${cat}`);
  await win.waitForTimeout(120);
}
async function addEntry(e) {
  await $('add-entry').click(); await expectVisible('form-title');
  await $('form-title').fill(e.title); await $('form-username').fill(e.username || ''); await $('form-password').fill(e.password);
  await $('form-url').fill(e.url || ''); await $('form-notes').fill(e.notes || ''); await $('form-save').click();
  await waitUntil(async () => { const d = $('detail-title'); return (await d.count()) > 0 && (await d.isVisible()) && (await d.innerText()) === e.title && !(await $('form-title').isVisible().catch(() => false)); }, `新增后详情显示「${e.title}」`, 25000);
}
async function selectEntry(title) {
  await win.locator('[data-testid="entry-row"]').filter({ hasText: title }).first().click();
  await waitUntil(async () => { const d = $('detail-title'); return (await d.count()) > 0 && (await d.isVisible()) && (await d.innerText()) === title; }, `详情显示「${title}」`);
}
async function editTitle(title, newTitle) {
  await selectEntry(title); await $('detail-edit').click(); await expectVisible('form-title');
  await $('form-title').fill(newTitle); await $('form-save').click();
  await waitUntil(async () => { const d = $('detail-title'); return (await d.count()) > 0 && (await d.isVisible()) && (await d.innerText()) === newTitle; }, `编辑后详情显示「${newTitle}」`, 25000);
}
async function openSettings() {
  await $('settings-open').click(); await expectVisible('settings-modal');
  await waitUntil(async () => { const rows = await win.locator('[data-testid="backup-row"]').count(); return rows === (await apiBackups()).length && rows > 0; }, '设置内备份历史加载', 20000);
}
async function closeSettings() { await $('settings-close').click(); await expectHidden('settings-modal'); }
const backupRow = (id) => win.locator(`[data-testid="backup-row"][data-backup-id="${id}"]`);

function startHost() {
  const args = ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', RUN_HOST, '-Exe', EXE, '-RunDir', RUN, '-Port', String(PORT), '-AutoLockMs', '600000'];
  const r = spawnSync('powershell.exe', args, { stdio: 'ignore', timeout: 30000, windowsHide: true });
  if (r.status !== 0) throw new Error('run-host failed status=' + r.status);
  for (let i = 0; i < 100; i++) {
    try { pid = parseInt(fs.readFileSync(path.join(RUN, 'pid.txt'), 'ascii').trim(), 10); if (pid > 0) break; } catch (_e) {}
    Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 100);
  }
  if (!pid) throw new Error('host did not start');
}
async function connectHost() {
  let page = null;
  for (let i = 0; i < 100 && !page; i++) {
    try {
      const list = await (await fetch(`http://127.0.0.1:${PORT}/json/list`)).json();
      if (list.some((t) => t.type === 'page' && /keycoffer\.local/.test(t.url || ''))) {
        browser = await chromium.connectOverCDP(`http://127.0.0.1:${PORT}`, { timeout: 20000 });
        page = browser.contexts()[0].pages().find((p) => /keycoffer\.local/.test(p.url()));
      }
    } catch (_e) {}
    if (!page) await sleep(300);
  }
  if (!page) throw new Error('CDP page not found');
  win = page;
  win.on('console', (m) => { if (m.type() === 'error') consoleErrors.push(m.text()); });
  win.on('pageerror', (e) => consoleErrors.push('pageerror: ' + e.message));
}
function waitExit(timeoutMs) {
  const end = Date.now() + timeoutMs;
  while (Date.now() < end) { try { process.kill(pid, 0); } catch (_e) { return true; } Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 150); }
  return false;
}
function runCli(args) {
  const env = { ...process.env, KEYCOFFER_DATA_DIR: DATA, KEYCOFFER_BACKUP_DIR: BACKUPS };
  const r = spawnSync('cmd.exe', ['/d', '/s', '/c', `"${CLI}" ${args.join(' ')}`], { env, encoding: 'utf8', timeout: 30000, windowsHide: true, windowsVerbatimArguments: true });
  const lines = (r.stdout || '').trim().split(/\r?\n/).filter(Boolean);
  if (r.status !== 0 || lines.length !== 1) throw new Error(`CLI ${args[0]} unexpected status=${r.status} lines=${lines.length}`);
  return JSON.parse(lines[0]);
}
function probeWindowIcons() {
  const script = path.join(ROOT, 'tests', 'ui', 'probe-window-icon.ps1');
  const r = spawnSync('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', script, '-ProcessId', String(pid), '-Exe', EXE], { encoding: 'utf8', timeout: 30000, windowsHide: true });
  const line = (r.stdout || '').trim().split(/\r?\n/).reverse().find((l) => l.trim().startsWith('{'));
  if (r.status !== 0 || !line) throw new Error('window icon probe failed: ' + String(r.stderr || r.stdout || '').slice(-300));
  return JSON.parse(line);
}

(async () => {
  let codeDigests = [];
  try {
    if (!fs.existsSync(EXE)) throw new Error('missing release exe: ' + EXE);
    console.log(`KEYCOFFER E2E dir=${BASE} exe=${EXE}`);
    startHost();
    await connectHost();
    await win.waitForSelector('#setup-password', { state: 'visible', timeout: 25000 });

    // 1. Boot + surface/version
    const surface = await win.evaluate(() => ({ requireType: typeof require, processType: typeof process, moduleType: typeof module, apiKeys: Object.keys(window.vaultAPI || {}).sort(), text: document.body.innerText }));
    const st0 = await win.evaluate(() => window.vaultAPI.getStatus());
    check('1.1 发布版隐藏启动、真实 Core 初始未初始化且锁定', st0 && st0.initialized === false && st0.locked === true, JSON.stringify({ initialized: st0.initialized, locked: st0.locked }));
    check('1.2 页面进程无 require/process/module 且非预览模式', surface.requireType === 'undefined' && surface.processType === 'undefined' && surface.moduleType === 'undefined' && !surface.text.includes('预览模式'));
    check('1.3 真实 Core 版本 5.0.0、临时备份目录 env 生效', st0.version === '5.0.0' && path.resolve(st0.backupDir).toLowerCase() === path.resolve(BACKUPS).toLowerCase(), 'version=' + st0.version);
    check('1.4 真实 Core 的恢复码/备份/改密等桥接 API 齐全', ['setup', 'unlock', 'lock', 'ackRecovery', 'addEntry', 'updateEntry', 'deleteEntry', 'backupNow', 'listBackups', 'restoreBackup', 'changeMasterPassword', 'resetSelfPassword', 'chooseBackupDir', 'resetBackupDir', 'copyTransient', 'onLocked'].every((k) => surface.apiKeys.includes(k)));
    const iconProbe = probeWindowIcons();
    const exeIcon = iconProbe.exeIcon || {}, winIcon = iconProbe.window || {};
    const darkKeyhole = (px) => Array.isArray(px) && px.length === 4 && px[0] === 255 && px[1] < 40 && px[2] < 60 && px[3] < 100;
    const brightCoffer = (px) => Array.isArray(px) && px.length === 4 && px[0] === 255 && px[1] >= 40 && px[2] >= 110 && px[3] >= 180;
    check('1.5 可执行文件内嵌 9 个 RT_ICON + 1 组 RT_GROUP_ICON，关联图标为钥匣：青色匣体+深色钥匙孔+透明圆角', iconProbe.resources.icons === 9 && iconProbe.resources.groups === 1 && exeIcon.width === 32 && brightCoffer(exeIcon.body) && darkKeyhole(exeIcon.keyhole) && exeIcon.corner[0] === 0, JSON.stringify({ resources: iconProbe.resources, exeIcon }));
    check('1.6 运行中宿主窗口已设置钥匣大/小图标：WM_GETICON 返回非空句柄且样本像素符合青色匣体+深色钥匙孔', Boolean(winIcon.big && winIcon.small) && String(winIcon.title || '').includes('KEYCOFFER') && winIcon.big.width >= 32 && winIcon.small.width >= 16 && brightCoffer(winIcon.big.body) && darkKeyhole(winIcon.big.keyhole) && brightCoffer(winIcon.small.body) && darkKeyhole(winIcon.small.keyhole) && winIcon.big.corner[0] <= 4 && winIcon.small.corner[0] <= 4, JSON.stringify(winIcon));

    // 2. Setup + one-time recovery kit + initial backups
    await $('setup-password').fill(P1); await $('setup-confirm').fill(P1); await $('setup-submit').click();
    await expectVisible('recovery-kit', 60000);
    const codes = await win.evaluate(() => ({ z: document.querySelector('[data-testid="recovery-zero-code"]').textContent, s: document.querySelector('[data-testid="recovery-self-code"]').textContent }));
    const codeRe = /^[23456789ABCDEFGHJKLMNPQRSTUVWXYZ]{32}$/;
    const zClean = codes.z.replace(/[^0-9A-Z]/g, ''), sClean = codes.s.replace(/[^0-9A-Z]/g, '');
    check('2.1 真实 Argon2id setup 成功，两把恢复码各 32 位 Base32 且不同', codeRe.test(zClean) && codeRe.test(sClean) && zClean !== sClean);
    codeDigests = [codes.z, codes.s, zClean, sClean, zClean.toLowerCase(), sClean.toLowerCase()].filter(Boolean);
    check('2.2 未勾选已保存时继续按钮禁用', await $('recovery-continue').isDisabled());
    await win.evaluate(() => { for (const id of ['recovery-zero-code', 'recovery-self-code']) { const el = document.querySelector(`[data-testid="${id}"]`); if (el) el.textContent = '••••-••••-••••-••••-••••-••••-••••-••••'; } });
    await shot('real-v5-recovery-kit-masked.png');
    await $('recovery-saved').check(); await $('recovery-continue').click();
    await expectUnlocked();
    let r = await expectRetention();
    check('2.3 确认恢复码后进入主界面；初始每区各有 1 份加密备份', r.z === 1 && r.s === 1);
    const stUnlocked = await win.evaluate(() => window.vaultAPI.getStatus());
    check('2.4 解锁态 getStatus 反映真实 Core', stUnlocked.initialized === true && stUnlocked.locked === false);

    // 3. zero zone CRUD + retention 3
    check('3.1 初始进入托管区分类', (await $('category-zero').getAttribute('aria-pressed')) === 'true');
    await addEntry(Z1); await addEntry(Z2); await editTitle(Z1.title, Z1_EDIT);
    await waitRowTitles([Z1_EDIT, Z2.title], 'zero 新增+编辑');
    r = await expectRetention();
    check('3.2 zero 三次写入后只保留最近 3 份，self 仍 1 份', r.z === 3 && r.s === 1);
    await selectEntry(Z2.title); await $('detail-delete').click(); await expectVisible('delete-confirm'); await $('delete-confirm').click();
    await waitUntil(async () => !(await rowTitles()).includes(Z2.title), 'zero 删除生效', 25000);
    await waitRowTitles([Z1_EDIT], 'zero 仅剩已编辑条目');
    r = await expectRetention();
    check('3.3 删除后再次写入触发轮转，zero 仍 3 份且 self 未动', r.z === 3 && r.s === 1);
    await waitNoToast();
    const geo = await win.evaluate(() => { const p = document.querySelector('.detail-panel'); const t = document.querySelector('[data-testid="detail-title"]'); const rect = p ? p.getBoundingClientRect() : null; return { scrollLeft: p ? p.scrollLeft : -1, vw: window.innerWidth, vh: window.innerHeight, right: rect ? rect.right : -1, title: t ? t.innerText : '' }; });
    check('3.4 真实 WebView2 1240×800 三栏完整、详情无横向偏移', geo.vw === 1240 && geo.vh === 800 && geo.scrollLeft === 0 && geo.right <= geo.vw && geo.title === Z1_EDIT, JSON.stringify(geo));
    await shot('real-v5-zero-main.png');

    // 4. self zone independent CRUD/backups
    await switchCategory('self'); await waitRowTitles([], 'self 初始为空');
    await addEntry(S1); await waitUntil(async () => (await rowTitles()).includes(S1.title), 'self 新增显示', 15000);
    await editTitle(S1.title, S1_EDIT);
    await waitRowTitles([S1_EDIT], 'self 编辑后列表');
    r = await expectRetention();
    check('4.1 self 增改独立轮转：zero=3、self=3，互不影响', r.z === 3 && r.s === 3);
    await waitNoToast();
    await shot('real-v5-self-main.png');
    await switchCategory('zero'); await waitRowTitles([Z1_EDIT], 'zero 不受 self 影响');
    await switchCategory('self');

    // 5. Settings: badges, retention text, immediate backup still capped 3+3
    await openSettings();
    const rows = await win.locator('[data-testid="backup-row"]').evaluateAll((els) => els.map((el) => ({ id: el.getAttribute('data-backup-id'), category: el.getAttribute('data-backup-category') })));
    const modalText = await $('settings-modal').innerText();
    check('5.1 设置显示两区徽章共 6 行、最近 3 份与 v5.0.0', rows.length === 6 && rows.some((x) => x.category === 'zero') && rows.some((x) => x.category === 'self') && rows.every((x) => x.category === x.id.split(':')[0]) && modalText.includes('最近 3 份') && modalText.includes('v5.0.0'), `rows=${rows.length}`);
    check('5.2 设置含更改/恢复默认备份目录入口（原生选择器本轮不点击以防离屏弹窗）', (await $('choose-backup-dir').count()) === 1 && (await $('reset-backup-dir').count()) === 1);
    await waitNoToast();
    await shot('real-v5-settings.png');
    await $('backup-now').click(); await expectToast('已创建新的加密备份');
    await waitUntil(async () => (await win.locator('[data-testid="backup-row"]').count()) === 6, '立即备份后仍 6 行', 20000);
    r = await expectRetention(); check('5.3 立即备份后磁盘/UI 仍各封顶 3 份', r.z === 3 && r.s === 3 && r.b.length === 6);
    const selfOldBackupId = r.b.find((x) => x.category === 'self').id; // P1 加密
    const zeroTargetId = r.b.find((x) => x.category === 'zero').id; // P1 加密

    // 6. Change master password P1 -> P2
    await $('change-old-password').fill(P1); await $('change-new-password').fill(P2); await $('change-confirm-password').fill(P2); await $('change-submit').click();
    await expectToast('主密码已更新', 40000);
    r = await expectRetention(); check('6.1 修改主密码成功并自动备份，仍各 3 份', r.z === 3 && r.s === 3);
    await closeSettings();
    await lockNow();
    await unlockWith(P1); await expectUnlockError();
    check('6.2 旧密码 P1 被拒后仍在锁屏', await $('unlock-password').isVisible());
    await unlockWith(P2); await expectUnlocked();
    await waitRowTitles([Z1_EDIT], 'P2 解锁后 zero 数据保留');
    await switchCategory('self'); await waitRowTitles([S1_EDIT], 'P2 解锁后 self 数据保留');

    // 7. zero keyless restore old snapshot while current password is P2
    await switchCategory('zero');
    await addEntry(Z3); await waitRowTitles([Z1_EDIT, Z3.title], 'zero 新增回滚项');
    r = await expectRetention(); check('7.1 zero 新写入后目标旧备份仍在 3 份窗口内', r.b.some((x) => x.id === zeroTargetId) && r.z === 3);
    await openSettings();
    const zrow = backupRow(zeroTargetId); check('7.2 能定位到改密前的 zero 旧备份行', (await zrow.count()) === 1);
    await zrow.locator('[data-action="restore-open"]').click(); await expectVisible('restore-keyless-note');
    check('7.3 zero 恢复弹窗不要求旧主密码（DPAPI 托管免密）', (await $('restore-backup-old-password').count()) === 0);
    await $('restore-submit').click(); await expectToast('已恢复托管区备份', 40000); await expectHidden('settings-modal');
    r = await expectRetention(); check('7.4 zero 免密恢复成功，轮转仍各 3 份', r.z === 3 && r.s === 3);
    await waitRowTitles([Z1_EDIT], 'zero 回到旧快照，回滚项消失');
    await switchCategory('self'); await waitRowTitles([S1_EDIT], 'zero 恢复不影响 self');

    // 8. self old-password restore: P2 rejected, P1 accepted, master password rolls back to P1
    await editTitle(S1_EDIT, S1_TEMP); await waitRowTitles([S1_TEMP], 'self 临时修改');
    r = await expectRetention(); check('8.1 self 临时修改轮转后旧 P1 快照仍在窗口内', r.b.some((x) => x.id === selfOldBackupId) && r.z === 3 && r.s === 3);
    await openSettings();
    const srow = backupRow(selfOldBackupId); check('8.2 能定位到旧 P1 加密 self 备份', (await srow.count()) === 1);
    await srow.locator('[data-action="restore-open"]').click(); await expectVisible('restore-backup-old-password');
    await $('restore-backup-old-password').fill(P2); await $('restore-submit').click(); await expectVisible('restore-error', 25000);
    check('8.3 用当前密码 P2 恢复 P1 旧快照被拒并显示错误', ((await $('restore-error').innerText()) || '').trim().length > 0);
    await waitUntil(async () => !(await $('restore-submit').isDisabled()), '恢复失败后按钮可重试', 20000);
    await $('restore-backup-old-password').fill(P1); await $('restore-submit').click(); await expectToast('已恢复私人区备份', 40000); await expectHidden('settings-modal');
    r = await expectRetention(); check('8.4 输入旧密码 P1 成功恢复 self，仍各 3 份', r.z === 3 && r.s === 3);
    await waitRowTitles([S1_EDIT], 'self 回到旧快照，临时改动消失');
    await switchCategory('zero'); await waitRowTitles([Z1_EDIT], 'self 恢复不影响 zero');
    await lockNow();
    await unlockWith(P2); await expectUnlockError();
    await unlockWith(P1); await expectUnlocked();
    await waitRowTitles([Z1_EDIT], '恢复后当前主密码回退为 P1，zero 可解');
    await switchCategory('self'); await waitRowTitles([S1_EDIT], 'P1 也可解 self');
    const stRestored = await win.evaluate(() => window.vaultAPI.getStatus());
    check('8.5 恢复后真实 Core 报告两区已初始化、已解锁且版本 5.0.0', Boolean(stRestored) && stRestored.initialized === true && stRestored.locked === false && stRestored.version === '5.0.0', JSON.stringify({ initialized: stRestored && stRestored.initialized, locked: stRestored && stRestored.locked, version: stRestored && stRestored.version }));

    // 9. Close gracefully, then verify persisted files through packaged native CLI wrapper
    check('9.1 全程页面无 console error / 未捕获异常', consoleErrors.length === 0, consoleErrors.slice(0, 2).join(' | '));
    await win.evaluate(() => { window.vaultAPI.close().catch(() => {}); });
    const exited = waitExit(15000);
    const hostLog = (() => { try { return fs.readFileSync(path.join(RUN, 'logs', 'host.log'), 'utf8'); } catch (_e) { return ''; } })();
    check('9.2 关闭窗口后原生宿主正常退出并清理（exit code=0）', exited && /host-cleanup-done/.test(hostLog) && /host-exit code=0/.test(hostLog));
    check('9.3 host.log 显示 WebView2 运行时、内嵌图标 small/big 已加载应用，且无启动/core/图标错误', /webview2-runtime version=/.test(hostLog) && /app-icon-resource=embedded small=\d+x\d+ big=\d+x\d+/.test(hostLog) && !/startup-error|core-error|app-icon-(load|apply)-failed/i.test(hostLog));

    const cliStatus = runCli(['status']);
    const cliList = runCli(['list']);
    const cliBackups = runCli(['list-backups']);
    const listText = JSON.stringify(cliList);
    const backupText = JSON.stringify(cliBackups);
    check('9.4 发布包 cli\\keycoffer.cmd 单行 JSON：status 报告 initialized/keyAvailable/1 条 zero 凭据', cliStatus.ok === true && cliStatus.data && cliStatus.data.initialized === true && cliStatus.data.keyAvailable === true && cliStatus.data.entryCount === 1, JSON.stringify({ ok: cliStatus.ok, initialized: cliStatus.data && cliStatus.data.initialized, keyAvailable: cliStatus.data && cliStatus.data.keyAvailable, entryCount: cliStatus.data && cliStatus.data.entryCount }));
    check('9.5 CLI list 读回原生 UI 写入的 zero 条目，且不包含 self 条目', cliList.ok === true && listText.includes(Z1_EDIT) && !listText.includes(S1_EDIT));
    check('9.6 CLI list-backups 只见 zero 区 3 份备份（绝不读取 self 备份）', cliBackups.ok === true && /keycoffer-/.test(backupText) && !/"category"\s*:\s*"self"/.test(backupText), `ok=${cliBackups.ok}`);

    // 10. Plaintext scan of isolated data/backup dirs (including old rotated snapshot? only retained files + data)
    const secrets = [P1, P2, Z1.password, Z2.password, Z3.password, S1.password, Z1.title, Z1_EDIT, S1.title, S1_EDIT, S1_TEMP, ...codeDigests];
    const files = [...walk(DATA), ...walk(BACKUPS)].filter((p) => { try { return fs.statSync(p).size <= 8 * 1024 * 1024; } catch (_e) { return false; } });
    let hits = [];
    for (const f of files) { const s = fs.readFileSync(f).toString('utf8'); for (const sec of secrets) { if (s.includes(sec)) hits.push(path.basename(f)); } }
    const vfiles = ['vault-zero.json', 'vault-self.json', 'agent-key.dpapi'].filter((n) => fs.existsSync(path.join(DATA, n)));
    check('10.1 data 目录含双区密文+DPAPI 托管密钥，且无明文/恢复码落盘', vfiles.length === 3 && hits.length === 0, `files=${files.length} scanned, hits=${hits.length}`);
    const vZero = JSON.parse(fs.readFileSync(path.join(DATA, 'vault-zero.json'), 'utf8'));
    const vSelf = JSON.parse(fs.readFileSync(path.join(DATA, 'vault-self.json'), 'utf8'));
    const zkp = vZero.keyProtection || {}, skp = vSelf.keyProtection || {};
    check('10.2 两区 vault 为独立 v2 密文外壳，zero 仅托管 type=agent，self=password+Argon2id+XChaCha20', vZero.format === 'keycoffer.vault' && vSelf.format === 'keycoffer.vault' && vZero.version === 2 && vSelf.version === 2 && vZero.category === 'zero' && vSelf.category === 'self' && zkp.type === 'agent' && Object.keys(zkp).length === 1 && skp.type === 'password' && skp.kdf && skp.kdf.algorithm === 'argon2id13' && skp.kdf.opslimit === 3 && skp.kdf.memlimit === 67108864 && skp.wrap && skp.wrap.algorithm === 'xchacha20poly1305-ietf', `zero=${zkp.type} self=${skp.type}/${skp.kdf && skp.kdf.algorithm}`);
    const zNames = new Set(zvb(path.join(BACKUPS, 'zero')).map((p) => path.basename(p)));
    const sNames = new Set(zvb(path.join(BACKUPS, 'self')).map((p) => path.basename(p)));
    check('10.3 两区备份目录各自独立存放 3 份 .zvb，无混放', zNames.size === 3 && sNames.size === 3 && [...zNames].every((n) => !sNames.has(n)));
  } catch (e) {
    check('KEYCOFFER E2E 未捕获异常', false, (e && e.message) || String(e));
    console.error(e && e.stack ? e.stack : e);
  } finally {
    try { if (browser) await browser.close(); } catch (_e) {}
    try { if (pid) spawnSync('powershell.exe', ['-NoProfile', '-Command', `Stop-Process -Id ${pid} -Force -ErrorAction SilentlyContinue`], { stdio: 'ignore', timeout: 10000 }); } catch (_e) {}
  }
  const failed = results.filter((x) => !x.pass);
  const report = { when: new Date().toISOString(), exe: EXE, cli: CLI, total: results.length, passed: results.length - failed.length, failed: failed.length, consoleErrors, screenshots, results };
  fs.writeFileSync(path.join(BASE, 'report.json'), JSON.stringify(report, null, 2));
  console.log(`===== KEYCOFFER E2E total=${results.length} passed=${results.length - failed.length} failed=${failed.length} consoleErrors=${consoleErrors.length} =====`);
  process.exit(failed.length || consoleErrors.length ? 1 : 0);
})();
