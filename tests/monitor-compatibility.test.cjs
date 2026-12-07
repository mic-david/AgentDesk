'use strict';

const {test} = require('node:test');
const assert = require('node:assert/strict');
const {monitor} = require('./support/monitor-fixture.cjs');

test('compatibility banner stays hidden for standard hosts', async () => {
  const ui = await monitor();
  const banner = ui.node('compatibilityBanner');
  assert.equal(banner.hidden, true);
  ui.snapshot.compatibility = {mode:'standard',experimental:false,allocationGated:false};
  await ui.poll();
  assert.equal(banner.hidden, true);
});

test('experimental pending banner displays status and triggers selftest, export, prompt copy and setup window', async () => {
  const ui = await monitor();
  ui.snapshot.compatibility = {
    mode: 'experimental',
    experimental: true,
    selfTestStatus: 'pending',
    allocationGated: true,
    gateReason: '当前运行在实验模式，须完成本机自测才开放任务分配。',
    driftDetected: false,
    verifiedSeatCount: 0,
    requiredSeatCount: 4,
    osBuild: '10.0.26200.7840',
    termsrvFileVersion: '10.0.26100.9949',
    actualTermsrvHash: '745969E2DD1DA94D7331D3155CAF06ED3F46F5E41E81EF002BCC6287493B9FCC',
    canOpenSetup: true
  };
  await ui.poll();
  const banner = ui.node('compatibilityBanner');
  assert.equal(banner.hidden, false);
  assert.match(banner.innerHTML, /实验模式 · 待本机自测/);
  assert.match(banner.innerHTML, /10\.0\.26100\.9949/);
  assert.match(banner.innerHTML, /已核验 0 个工位 · 当前容量 4 个工位 · 任务分配暂缓/);
  assert.match(banner.innerHTML, /须完成本机自测才开放任务分配/);
  assert.match(banner.innerHTML, /以只读方式核验会话身份、桌面就绪状态、实时画面和键鼠能力/);

  await ui.click('compat-selftest', '');
  assert.equal(ui.posts[0].url, '/api/ui/compatibility/selftest');

  await ui.click('compat-export', '');
  assert.equal(ui.downloads.length, 1);
  assert.equal(ui.downloads[0].filename, 'AgentDesk-Compatibility-Report.json');

  await ui.click('compat-prompt', '');
  assert.equal(ui.copied.length, 1);
  assert.match(ui.copied[0], /local adaptation prompt/);

  await ui.click('compat-setup', '');
  assert.equal(ui.posts[1].url, '/api/ui/compatibility/open-setup');
});

test('passed experimental host keeps experimental badge; drift disables selftest and shows update warning', async () => {
  const ui = await monitor();
  ui.snapshot.compatibility = {
    mode: 'experimental',
    experimental: true,
    selfTestStatus: 'passed',
    allocationGated: false,
    driftDetected: false,
    verifiedSeatCount: 2,
    requiredSeatCount: 2,
    osBuild: '10.0.26200.7840',
    termsrvFileVersion: '10.0.26100.9949',
    actualTermsrvHash: '745969E2DD1DA94D7331D3155CAF06ED3F46F5E41E81EF002BCC6287493B9FCC',
    canOpenSetup: true
  };
  await ui.poll();
  assert.match(ui.node('compatibilityBanner').innerHTML, /实验模式 · 本机自测已通过/);
  assert.match(ui.node('compatibilityBanner').innerHTML, /已核验 2 个工位 · 当前容量 2 个工位 · 兼容性核验允许任务分配/);
  assert.match(ui.node('compatibilityBanner').className, /\bpassed\b/);

  ui.snapshot.compatibility = {
    ...ui.snapshot.compatibility,
    selfTestStatus: 'drift_detected',
    driftDetected: true,
    allocationGated: true,
    failureReason: 'Windows Update changed termsrv.dll'
  };
  await ui.poll();
  const banner = ui.node('compatibilityBanner');
  assert.match(banner.innerHTML, /实验模式 · Windows 会话文件已变化/);
  assert.match(banner.innerHTML, /Windows Update changed termsrv\.dll/);
  assert.match(banner.innerHTML, /data-action="compat-selftest"[^>]*disabled/);
  assert.match(banner.className, /\bfailed\b/);
  await ui.click('compat-selftest', '');
  assert.deepEqual(ui.posts,[]);
});

test('capacity and partial states disclose the actual verified and required counts', async () => {
  const ui = await monitor();
  const banner = ui.node('compatibilityBanner');
  const compatibility = {
    mode:'experimental',experimental:true,allocationGated:true,requiredSeatCount:6,
    gateReason:'请登录所需工位后重新运行本机自测。'
  };
  for (const [status,label,count] of [
    ['capacity_pending','当前容量待核验',2],
    ['single_seat_verified','部分工位已核验',4],
    ['failed','本机自测失败',0]
  ]) {
    ui.snapshot.compatibility = {...compatibility,selfTestStatus:status,verifiedSeatCount:count};
    await ui.poll();
    assert.equal(banner.hidden,false);
    assert.ok(banner.innerHTML.includes(label));
    assert.ok(banner.innerHTML.includes(`已核验 ${count} 个工位 · 当前容量 6 个工位 · 任务分配暂缓`));
    assert.doesNotMatch(banner.innerHTML,/单席|两席|已通过|输入隔离/);
    assert.doesNotMatch(banner.innerHTML,/data-action="compat-selftest"[^>]*disabled/);
  }
  await ui.click('compat-selftest','');
  assert.deepEqual(ui.posts,[{url:'/api/ui/compatibility/selftest',body:{}}]);
});

test('a non-experimental provider under review exposes its gate without allowing self-test', async () => {
  const ui = await monitor();
  const banner = ui.node('compatibilityBanner');
  ui.snapshot.compatibility = {
    mode:'review',experimental:false,selfTestStatus:'configuration_blocked',allocationGated:true,
    verifiedSeatCount:0,requiredSeatCount:2,gateReason:'当前 <provider> 的会话配置无法核实。',canOpenSetup:true
  };
  await ui.poll();
  assert.equal(banner.hidden,false);
  assert.match(banner.className,/\bfailed\b/);
  assert.match(banner.innerHTML,/Windows 会话配置待核实/);
  assert.match(banner.innerHTML,/当前 &lt;provider&gt; 的会话配置无法核实/);
  assert.doesNotMatch(banner.innerHTML,/实验模式|<provider>/);
  assert.match(banner.innerHTML,/data-action="compat-selftest"[^>]*disabled/);
  await ui.click('compat-selftest','');
  assert.deepEqual(ui.posts,[]);
  await ui.click('compat-setup','');
  assert.deepEqual(ui.posts,[{url:'/api/ui/compatibility/open-setup',body:{}}]);
});

test('a non-experimental drift status offers recovery even without a drift flag', async () => {
  const ui = await monitor();
  const banner = ui.node('compatibilityBanner');
  ui.snapshot.compatibility = {
    mode:'review',experimental:false,selfTestStatus:'drift_detected',allocationGated:true,canOpenSetup:false
  };
  await ui.poll();
  assert.equal(banner.hidden,false);
  assert.match(banner.innerHTML,/Windows 会话文件已变化/);
  assert.match(banner.innerHTML,/data-action="compat-selftest"[^>]*disabled/);
  assert.match(banner.innerHTML,/data-action="compat-setup"[^>]*disabled/);
  await ui.click('compat-selftest','');
  assert.deepEqual(ui.posts,[]);
});

test('verified host collapses into a header status; details toggle and failures always expand', async () => {
  const ui = await monitor();
  ui.snapshot.compatibility = {mode:'experimental', selfTestStatus:'passed', allocationGated:false,
    verifiedSeatCount:2, requiredSeatCount:2, canOpenSetup:true};
  await ui.poll();
  const banner = ui.node('compatibilityBanner'), summary = ui.node('compatibilitySummary');
  assert.equal(banner.hidden,true);
  assert.equal(summary.hidden,false);
  assert.equal(summary.textContent,'本机已验证 · 2 席');
  assert.match(summary.title,/实验配置/);
  assert.equal(summary.getAttribute('aria-expanded'),'false');
  await ui.click('compat-toggle','');
  assert.equal(banner.hidden,false);
  assert.equal(summary.getAttribute('aria-expanded'),'true');
  assert.match(banner.innerHTML,/实验模式/);
  await ui.poll();
  assert.equal(banner.hidden,false,'polling keeps explicitly opened details');
  await ui.click('compat-toggle','');
  assert.equal(banner.hidden,true);
  ui.snapshot.compatibility = {...ui.snapshot.compatibility, selfTestStatus:'failed', allocationGated:true, failureReason:'fixture failure'};
  await ui.poll();
  assert.equal(banner.hidden,false);
  assert.equal(summary.hidden,true);
  assert.match(banner.innerHTML,/fixture failure/);
  await ui.click('compat-toggle','');
  assert.equal(banner.hidden,false,'stale collapse controls cannot hide a failure');
});
