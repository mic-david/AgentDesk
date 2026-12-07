'use strict';

const {test} = require('node:test');
const assert = require('node:assert/strict');
const {setImmediate: nextTurn} = require('node:timers/promises');
const {monitor} = require('./support/monitor-fixture.cjs');

const request = {url:'/api/ui/seats/seat-01/cleanup-report',body:{expectedTaskId:'task-A',leaseGeneration:42}};
const added = {hwnd:33001,processId:9101,title:'<Report & Sheet>',className:'<Grid&View>',processName:'<Sheet&App>'};
const baseline = {hwnd:44001,processId:9201,title:'Old workbook',className:'Workbook',processName:'Office'};

function report(changes = {}) {
  return {
    seatId:'seat-01',taskId:'task-A',leaseGeneration:42,sessionId:7,observedAt:'2026-12-07T12:34:56Z',
    controllerWitness:{pid:6901,instance:'fixture',wakeAttemptId:null},historicalControllerEvidenceUnavailable:false,
    baselinePresent:true,baselineCount:2,currentCount:2,unchangedCount:1,
    added:[added],missing:[{processId:9301,hwnd:55001}],current:[baseline,added],...changes
  };
}

async function cleanupSeat(pendingOutcome = 'ended', overrides = {}) {
  const ui = await monitor({
    taskId:'task-A',status:'needs_attention',online:true,sessionId:7,
    canCleanupReport:true,setupStatus:null,canStartLogin:false,...overrides
  });
  ui.snapshot.tasks.push({
    id:'task-A',title:'工作簿清理',status:'needs_attention',pendingOutcome,seatId:'seat-01',leaseGeneration:42
  });
  await ui.poll();
  assert.ok(!ui.node('dialog').open,'the home page exposes cleanup controls directly');
  return ui;
}

function onlyReportWasRequested(ui) { assert.deepEqual(ui.posts,[request]); }
function readOnlyDialog(body) {
  const actions = [...body.matchAll(/data-action="([^"]+)"/g)].map(match=>match[1]);
  assert.ok(actions.every(action=>action==='close'));
  assert.doesNotMatch(body,/<form\b|data-screen=|data-input-tools=/);
}

const retainedTitle = '已核实系统输入窗口，保留运行';
const unresolvedTitle = '仍待核实的新增窗口';
const systemWindow = {hwnd:66001,processId:7101,title:'输入体验',processName:'TextInputHost',className:'Windows.UI.Core.CoreWindow'};
const lookalikeWindow = {...systemWindow,hwnd:66002,processId:7102};
const exactTicks = '639321456789012345';
const evidence = {hwnd:66001,processId:7101,sessionId:7,processStartUtcTicks:exactTicks,
  imagePath:'C:\\Windows\\SystemApps\\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\\TextInputHost.exe',
  signatureStatus:'Valid',signer:'Microsoft Windows',windowClass:'Windows.UI.Core.CoreWindow'};
const reason = '签名未核实 <audit & reason>';

function wireReport(value) {
  // A native Int64 is a JSON number. Construct its original decimal spelling without JS rounding.
  const json = JSON.stringify(value).replaceAll('"processStartUtcTicks":"'+exactTicks+'"','"processStartUtcTicks":'+exactTicks);
  return new Response(json,{headers:{'Content-Type':'application/json'}});
}

function classifiedReport(changes = {}) {
  return report({
    baselineCount:1,unchangedCount:1,currentCount:3,
    current:[baseline,systemWindow,lookalikeWindow],added:[systemWindow,lookalikeWindow],missing:[],
    retainedSystemWindows:[evidence],unresolvedAdded:[lookalikeWindow],
    unresolvedReasons:[{processId:lookalikeWindow.processId,hwnd:lookalikeWindow.hwnd,reason}],
    windowSetChangedDuringVerification:false,...changes
  });
}

function windowSection(body, name) {
  const names = [retainedTitle,unresolvedTitle,'新增窗口','基线中已消失的窗口','当前窗口'];
  const sections = [...body.matchAll(/<(h[2-6]|summary)\b[^>]*>([\s\S]*?)<\/\1>/g)]
    .map(match=>({index:match.index,label:match[2].replace(/<[^>]+>/g,'').trim()}))
    .filter(heading=>names.some(prefix=>heading.label.startsWith(prefix)));
  const at = sections.findIndex(heading=>heading.label.startsWith(name));
  assert.notEqual(at,-1,'missing report section: '+name);
  return body.slice(sections[at].index,sections[at+1]?.index ?? body.length);
}

test('v8 shows verified evidence and unresolved reasons separately while preserving every original addition',async ()=>{
  const ui=await cleanupSeat();
  ui.onPost(()=>wireReport(classifiedReport()));
  await ui.click('cleanup-report');
  const body=ui.panel();
  const retained=windowSection(body,retainedTitle);
  const unresolved=windowSection(body,unresolvedTitle);
  const original=windowSection(body,'新增窗口');
  for (const value of ['7101','66001','Microsoft Windows','Valid',evidence.imagePath,evidence.windowClass]) {
    assert.ok(retained.includes(value),'missing retained evidence field: '+value);
  }
  assert.match(retained,/会话\s*[:：]?\s*7|WTS\s*[:：]?\s*7/i);
  assert.ok(retained.includes(exactTicks),'process start ticks retain native Int64 precision');
  assert.doesNotMatch(retained,/7102|66002|audit &amp; reason/);
  for (const value of ['7102','66002','输入体验','TextInputHost','&lt;audit &amp; reason&gt;']) {
    assert.ok(unresolved.includes(value),'missing unresolved window or reason: '+value);
  }
  assert.doesNotMatch(unresolved,/7101|66001|<audit/);
  for (const value of ['7101','66001','7102','66002']) assert.ok(original.includes(value));
  readOnlyDialog(body);
  onlyReportWasRequested(ui);
});

test('reported signer and per-window rejection reason render as text',async ()=>{
  const ui=await cleanupSeat();
  ui.onPost(()=>wireReport(classifiedReport({
    retainedSystemWindows:[{...evidence,signer:'<untrusted & signer>'}]
  })));
  await ui.click('cleanup-report');
  const body=ui.panel();
  assert.match(windowSection(body,retainedTitle),/&lt;untrusted &amp; signer&gt;/);
  assert.match(windowSection(body,unresolvedTitle),/&lt;audit &amp; reason&gt;/);
  assert.doesNotMatch(body,/<untrusted|<audit/);
  readOnlyDialog(body);
  onlyReportWasRequested(ui);
});

test('rejection reasons follow the PID and HWND even when two anonymous sibling windows have reversed reason order',async ()=>{
  const ui=await cleanupSeat();
  const sibling={...lookalikeWindow,hwnd:66003};
  const unresolved=[lookalikeWindow,sibling];
  ui.onPost(()=>wireReport(classifiedReport({
    current:[baseline,...unresolved],added:unresolved,retainedSystemWindows:[],unresolvedAdded:unresolved,
    unresolvedReasons:[{processId:sibling.processId,hwnd:sibling.hwnd,reason:'SECOND_REASON'},
      {processId:lookalikeWindow.processId,hwnd:lookalikeWindow.hwnd,reason:'FIRST_REASON'}]
  })));
  await ui.click('cleanup-report');
  const body=ui.panel();
  assert.ok(!body.includes(retainedTitle));
  const group=windowSection(body,unresolvedTitle);
  const rows=[...group.matchAll(/<li\b[^>]*>([\s\S]*?)<\/li>/g)].map(m=>m[1]);
  assert.ok(rows.some(row=>row.includes('66002') && row.includes('FIRST_REASON') && !row.includes('SECOND_REASON')));
  assert.ok(rows.some(row=>row.includes('66003') && row.includes('SECOND_REASON') && !row.includes('FIRST_REASON')));
  onlyReportWasRequested(ui);
});

test('an overlapping partition does not label an unknown addition as verified',async ()=>{
  const ui=await cleanupSeat();
  ui.onPost(()=>wireReport(classifiedReport({unresolvedAdded:[systemWindow]})));
  await ui.click('cleanup-report');
  const body=ui.panel();
  assert.ok(!body.includes(retainedTitle));
  const original=windowSection(body,'新增窗口');
  assert.ok(original.includes('66001') && original.includes('66002'));
  onlyReportWasRequested(ui);
});

for (const outcome of ['ended','completed','queued']) {
  test('cleanup report reads guarded window differences for pending '+outcome, async ()=>{
    const ui = await cleanupSeat(outcome);
    const actions = ui.cardMarkup('.seat-actions');
    assert.match(actions,/data-action="cleanup-report"[^>]*aria-label="查看清理报告"/);
    assert.match(actions,/data-action="retry-cleanup"[^>]*aria-label="重试清理"/);
    assert.doesNotMatch(ui.cardMarkup('.seat-options-body'),/data-action="(?:cleanup-report|retry-cleanup)"/);
    assert.equal(ui.posts.length,0);
    ui.onPost(()=>Response.json(report()));
    await ui.click('cleanup-report');
    onlyReportWasRequested(ui);
    const body=ui.panel();
    readOnlyDialog(body);
    assert.match(body,/&lt;Report &amp; Sheet&gt;/);
    assert.match(body,/&lt;Grid&amp;View&gt;/);
    assert.match(body,/&lt;Sheet&amp;App&gt;/);
    assert.doesNotMatch(body,/<Report |<Grid&|<Sheet&/);
    for (const id of [9101,33001,9301,55001]) assert.ok(body.includes(String(id)));
    assert.doesNotMatch(body,/Old workbook/);
    assert.doesNotMatch(body,/缺少任务开始时的控制器身份证据/);
    assert.ok(!body.includes(retainedTitle) && !body.includes(unresolvedTitle),'v7 cannot classify additions without evidence fields');
    await ui.click('close');
    onlyReportWasRequested(ui);
  });
}

test('cleanup guidance and confirmed retry leave normal shutdown and task controls gated',async ()=>{
  const error = '桌面仍有归属未确认的新窗口（PID 9101，HWND 33001）。';
  const ui = await cleanupSeat('completed',{error,canLogin:true});
  const actions = ui.cardMarkup('.seat-actions');
  assert.match(ui.cardPanel(),/桌面仍有归属未确认的新窗口/);
  assert.match(actions,/查看清理报告。如能确认窗口归属，保存并关闭相关窗口后再重试/);
  assert.match(actions,/清理通过后才能关闭工位/);
  assert.match(ui.cardButton('shutdown'),/disabled title="请先重试清理并等待工位归还"/);
  assert.match(ui.cardButton('end'),/disabled title="工位已进入清理流程，请重试清理"/);
  assert.match(ui.cardButton('pause'),/disabled title="任务正在等待清理"/);
  assert.doesNotMatch(ui.cardButton('native-open'),/disabled/);
  await ui.clickCard('cleanup-help');
  await ui.clickCard('cleanup-note');
  for (const action of ['shutdown','end','pause','resume']) await ui.click(action);
  assert.deepEqual(ui.posts,[]);
  assert.ok(!ui.node('dialog').open);
  await ui.click('retry-cleanup');
  assert.match(ui.panel(),/清理此任务拥有的进程/);
  assert.deepEqual(ui.posts,[]);
  ui.onPost(()=>{
    Object.assign(ui.seat,{taskId:null,status:'idle',leaseGeneration:43,canCleanupReport:false,error:null});
    Object.assign(ui.snapshot.tasks[0],{seatId:null,status:'completed',pendingOutcome:null});
  });
  await ui.click('confirm-cleanup');
  assert.deepEqual(ui.posts,[{...request,url:'/api/ui/seats/seat-01/retry-cleanup'}]);
  assert.doesNotMatch(ui.cardPanel(),/data-action="(?:cleanup-report|retry-cleanup)"/);
});

test('an older seat snapshot cannot open or confirm retry against a later lease',async ()=>{
  const ui = await cleanupSeat();
  const staleRetry = ui.cardButton('retry-cleanup');
  await ui.update({leaseGeneration:43});
  ui.dispatchClick('retry-cleanup',ui.seat.id,staleRetry);
  await nextTurn();
  assert.ok(!ui.node('dialog').open);
  await ui.click('retry-cleanup');
  assert.ok(ui.button('confirm-cleanup'));
  await ui.update({leaseGeneration:44});
  assert.match(ui.panel(),/最新任务归属/);
  await ui.click('confirm-cleanup');
  assert.deepEqual(ui.posts,[]);
});

test('a quarantined seat awaiting its controller gives a reason and keeps retry blocked',async ()=>{
  const ui = await cleanupSeat('queued',{online:false,canCleanupReport:false});
  const actions = ui.cardMarkup('.seat-actions');
  assert.match(actions,/<p class="cleanup-help">等待原子桌面重新连接<\/p>/);
  assert.match(ui.cardButton('retry-cleanup'),/disabled/);
  assert.doesNotMatch(actions,/data-action="cleanup-report"/);
  await ui.click('retry-cleanup');
  assert.ok(!ui.node('dialog').open);
  assert.deepEqual(ui.posts,[]);
});

test('missing baseline shows only current windows and discloses absent historical evidence',async ()=>{
  const ui=await cleanupSeat();
  ui.onPost(()=>Response.json(report({baselinePresent:false,baselineCount:null,unchangedCount:null,
    added:null,missing:null,historicalControllerEvidenceUnavailable:true})));
  await ui.click('cleanup-report');
  const body=ui.panel();
  assert.match(body,/没有可比较的窗口基线/);
  assert.match(body,/当前窗口/);
  assert.match(body,/Old workbook/);
  assert.match(body,/&lt;Sheet&amp;App&gt;/);
  assert.match(body,/缺少任务开始时的控制器身份证据/);
  assert.doesNotMatch(body,/<h4>新增窗口|已消失的窗口/);
  assert.ok(!body.includes(retainedTitle) && !body.includes(unresolvedTitle));
  readOnlyDialog(body);
  onlyReportWasRequested(ui);
});

test('v8 report without a baseline lists only current windows and makes no classification claim',async ()=>{
  const ui=await cleanupSeat();
  ui.onPost(()=>Response.json(classifiedReport({baselinePresent:false,baselineCount:null,unchangedCount:null,
    added:null,missing:null,retainedSystemWindows:[],unresolvedAdded:null,unresolvedReasons:[]})));
  await ui.click('cleanup-report');
  const body=ui.panel();
  assert.match(body,/没有可比较的窗口基线/);
  const current=windowSection(body,'当前窗口');
  for (const value of ['7101','66001','7102','66002']) assert.ok(current.includes(value));
  assert.ok(!body.includes(retainedTitle) && !body.includes(unresolvedTitle));
  assert.doesNotMatch(body,/<h4>新增窗口|已消失的窗口/);
  onlyReportWasRequested(ui);
});

test('legacy capabilities and ineligible cleanup state cannot request a report',async ()=>{
  for (const [outcome,overrides] of [
    ['ended',{canCleanupReport:undefined}],['completed',{canCleanupReport:false}],['ended',{canCleanupReport:'true'}],
    ['running',{}],['ended',{status:'running'}]
  ]) {
    const ui=await cleanupSeat(outcome,overrides);
    assert.doesNotMatch(ui.cardPanel(),/data-action="cleanup-report"/);
    await ui.click('cleanup-report');
    assert.equal(ui.posts.length,0);
  }
});

for (const [name,changed] of [['task',{taskId:'task-B'}],['generation',{leaseGeneration:43}]]) {
  for (const pending of [false,true]) {
    test((pending?'pending':'displayed')+' cleanup report is invalidated when '+name+' changes',async ()=>{
      const ui=await cleanupSeat();
      ui.snapshot.tasks.push({...ui.snapshot.tasks[0],id:'task-B'});
      let finish;
      const delay=new Promise(resolve=>{finish=resolve;});
      ui.onPost(()=>pending?delay:Response.json(report()));
      ui.dispatchClick('cleanup-report');
      await nextTurn();
      onlyReportWasRequested(ui);
      if (!pending) assert.match(ui.panel(),/33001/);
      await ui.update(changed);
      if (pending) {
        finish(Response.json(report()));
        await nextTurn();
      }
      assert.doesNotMatch(ui.panel(),/33001|Report &amp; Sheet/);
      assert.match(ui.panel(),/失效|变化/);
      // Returning to the original identifiers must never revive an expired result.
      await ui.update({taskId:'task-A',leaseGeneration:42});
      assert.doesNotMatch(ui.panel(),/33001|Report &amp; Sheet/);
      onlyReportWasRequested(ui);
    });
  }
}

test('a response for a different controller session is discarded without further operations',async ()=>{
  const ui=await cleanupSeat();
  ui.onPost(()=>Response.json(report({sessionId:9})));
  await ui.click('cleanup-report');
  assert.doesNotMatch(ui.panel(),/33001|Report &amp; Sheet/);
  assert.match(ui.panel(),/读取报告失败|无法核实|未能核对/);
  onlyReportWasRequested(ui);
});
