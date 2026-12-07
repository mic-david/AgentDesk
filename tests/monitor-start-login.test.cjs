'use strict';

const {test} = require('node:test');
const assert = require('node:assert/strict');
const {setImmediate: turn} = require('node:timers/promises');
const {readFileSync} = require('node:fs');
const path = require('node:path');
const {monitor} = require('./support/monitor-fixture.cjs');

test('offline preview starts the native seat directly and suppresses repeated startup while the broker is preparing it', async () => {
  const ui = await monitor({sessionId:99});
  assert.match(ui.cardPanel(), /上次 Windows 会话 7/);
  assert.doesNotMatch(ui.cardPanel(), /Windows 会话 99|<input\b|<form\b/i);
  assert.match(ui.cardPanel(), /控制器未运行，需要先启动/);
  assert.match(ui.cardButton('native-start'), /接管工位/);
  assert.deepEqual(ui.posts, []);
  ui.onPost(() => Object.assign(ui.seat, {
    leaseGeneration:43,setupStatus:'requested',operatorSetup:true,setupOwner:true,canStartLogin:false
  }));
  await ui.clickCard();
  assert.deepEqual(ui.posts,[{url:'/api/ui/seats/seat-01/start-login',body:{expectedTaskId:null,leaseGeneration:42}}]);
  assert.ok(!ui.node('dialog').open);
  assert.match(ui.cardPanel(), /等待启动|正在启动/);
  assert.match(ui.cardButton('native-start'), /\bdisabled\b/);
  await ui.click('native-start');
  await ui.update({setupStatus:'starting',online:true});
  assert.equal(ui.cardButton('native-open'),undefined);
  assert.equal(ui.cardButton('native-return'),undefined);
  assert.equal(ui.posts.length,1);
});

test('new seat, disabled runtime and pre-v3 server each show their actual capabilities', async () => {
  const ui = await monitor({previouslyEnrolled:false,setupStatus:'unprovisioned',lastSessionId:null});
  assert.match(ui.cardPanel(),/新工位/);
  assert.doesNotMatch(ui.cardPanel(),/上次 Windows 会话/);
  await ui.update({canStartLogin:false,startupUnavailableReason:'此安装无法启动控制器'});
  assert.match(ui.cardPanel(), /此安装无法启动控制器/);
  assert.match(ui.cardButton('native-start'), /\bdisabled\b/);
  await ui.click('native-start');
  await ui.update({canStartLogin:undefined,startupUnavailableReason:null});
  assert.match(ui.cardPanel(),/未提供手动启动工位功能/);
  assert.equal(ui.posts.length,0);
});

test('extended=16 startup errors identify the graphics desktop failure and preserve the original on the card', async () => {
  const raw = 'RDP: 管理员结束了连接或网络中断。code=1 extended=16\n原始事件 <04>';
  const ui = await monitor({setupStatus:'waiting_setup',setupMessage:raw});
  assert.match(ui.cardPanel(), /Windows 未能启动此工位的图形桌面。其他工位可继续使用。/);
  assert.match(ui.cardPanel(), /图形进程异常退出（扩展代码 16）/);
  assert.ok(ui.cardPanel().includes('<summary>原始错误</summary><pre>' + raw.replace('<04>', '&lt;04&gt;') + '</pre>'));
  for (const message of ['code=16 extended=0', 'extended=160', 'extended=16.2']) {
    await ui.update({setupMessage:message});
    assert.ok(ui.cardPanel().includes(message));
    assert.doesNotMatch(ui.cardPanel(), /图形进程异常退出/);
  }
});

test('a retry uses guarded startup even if the controller connects before validation finishes', async () => {
  const ui = await monitor({online:true,operatorSetup:true,setupOwner:true,setupStatus:'waiting_setup',setupMessage:'核验失败 <b>fixture</b>'});
  assert.match(ui.cardButton('native-start'), /接管工位/);
  assert.match(ui.cardPanel(), /核验失败 &lt;b&gt;fixture&lt;\/b&gt;/);
  assert.equal(ui.cardButton('native-open'), undefined);
  await ui.click('native-start');
  assert.equal(ui.posts[0].url,'/api/ui/seats/seat-01/start-login');
});

test('failed setup stays with the old tab until the broker explicitly grants reclaim', async () => {
  const ui = await monitor({operatorSetup:true,setupOwner:false,setupStatus:'waiting_setup',canStartLogin:false});
  assert.match(ui.cardButton('native-start'), /\bdisabled\b/);
  await ui.click('native-start');
  await ui.update({setupReclaimable:true,canStartLogin:false});
  await ui.click('native-start');
  assert.equal(ui.posts.length,0);
  await ui.update({canStartLogin:true});
  assert.doesNotMatch(ui.cardButton('native-start'), /\bdisabled\b/);
  assert.equal(ui.posts.length,0);
  await ui.click('native-start');
  assert.deepEqual(ui.posts,[{url:'/api/ui/seats/seat-01/start-login',body:{expectedTaskId:null,leaseGeneration:42}}]);
});

test('native takeover requires explicit adoption before a different tab can return the verified desktop', async () => {
  const ui = await monitor({
    online:true,taskId:'task-2',status:'paused',setupStatus:null,nativeLogin:'active',nativeLoginOwner:false,
    canStartLogin:false,canLogin:false,capabilities:['native_login','screenshot']
  });
  assert.match(ui.cardButton('native-open'),/\bdisabled\b/);
  assert.match(ui.cardButton('native-return'),/\bdisabled\b/);
  await ui.click('native-open'); await ui.click('native-return');
  await ui.update({nativeLoginReclaimable:true,canLogin:false});
  await ui.click('native-open');
  assert.equal(ui.posts.length,0);
  await ui.update({canLogin:true});
  assert.match(ui.cardButton('native-return'),/\bdisabled\b/);
  await ui.click('native-return');
  assert.equal(ui.posts.length,0);
  ui.onPost(({url}) => {
    if (url.endsWith('/login')) Object.assign(ui.seat,{nativeLoginOwner:true,nativeLoginReclaimable:false,leaseGeneration:43});
    else Object.assign(ui.seat,{nativeLogin:null,nativeLoginOwner:false,leaseGeneration:44});
  });
  await ui.click('native-open');
  assert.doesNotMatch(ui.cardButton('native-return'),/\bdisabled\b/);
  await ui.click('native-return');
  assert.deepEqual(ui.posts,[
    {url:'/api/ui/seats/seat-01/login',body:{expectedTaskId:'task-2',leaseGeneration:42}},
    {url:'/api/ui/seats/seat-01/login-return',body:{expectedTaskId:'task-2',leaseGeneration:43}}
  ]);
  assert.equal(ui.seat.status,'paused');
  assert.ok(!ui.node('dialog').open);
});

test('a detached action from a previous lease cannot take over the next occupant', async () => {
  const ui = await monitor({online:true,status:'running',taskId:'a',setupStatus:null,canLogin:true});
  const old = ui.cardButton('native-open');
  await ui.update({taskId:'b',leaseGeneration:43});
  ui.dispatchClick('native-open',ui.seat.id,old); await turn();
  assert.deepEqual(ui.posts,[]);
  await ui.clickCard('body');
  assert.deepEqual(ui.posts,[{url:'/api/ui/seats/seat-01/login',body:{expectedTaskId:'b',leaseGeneration:43}}]);
  assert.ok(!ui.node('dialog').open);
});

test('desktop fences, cursor preference and task controls are independent of browser input',async () => {
  const ui = await monitor({online:true,status:'running',taskId:'a',setupStatus:null,canLogin:true,
    showCursor:false,capabilities:['screenshot','mouse_pos','native_login']});
  ui.snapshot.tasks.push({id:'a',title:'校对',status:'running',seatId:ui.seat.id});
  await ui.poll();
  await ui.click('showCursor');
  assert.deepEqual(ui.posts.pop(),{url:'/api/ui/seats/seat-01/settings',body:{expectedTaskId:'a',leaseGeneration:42,showCursor:true}});
  await ui.click('pause');
  assert.deepEqual(ui.posts.pop(),{url:'/api/ui/tasks/a/pause',body:{leaseGeneration:42}});
  await ui.click('native-open');
  assert.deepEqual(ui.posts.pop(),{url:'/api/ui/seats/seat-01/login',body:{expectedTaskId:'a',leaseGeneration:42}});
  await ui.update({status:'paused',nativeLogin:'active',nativeLoginOwner:true,nativeLoginMessage:'若 Windows 提示登录，请在本机窗口输入凭据。'});
  assert.match(ui.cardPanel(),/原生接管中/);
  assert.match(ui.cardPanel(),/若 Windows 提示登录/);
  await ui.click('showCursor'); await ui.click('resume');
  assert.deepEqual(ui.posts,[]);
  await ui.update({nativeLogin:null,nativeLoginOwner:false,nativeLoginMessage:null,leaseGeneration:43});
  assert.equal(ui.cardButton('native-return'),undefined);
  assert.ok(ui.cardButton('resume'));
  assert.deepEqual(ui.posts,[],'automatic verification never resumes Agent input from this browser');
  await ui.click('resume');
  assert.deepEqual(ui.posts.pop(),{url:'/api/ui/tasks/a/resume',body:{leaseGeneration:43}});
  await ui.click('end'); await ui.click('close');
  assert.deepEqual(ui.posts,[]);
  await ui.click('end'); await ui.click('confirm-end');
  assert.deepEqual(ui.posts.pop(),{url:'/api/ui/tasks/a/end',body:{leaseGeneration:43}});
});

test('home has no independent settings or interactive desktop overlay',async () => {
  const dir=path.join(__dirname,'../src/AgentDesk.Broker/wwwroot');
  const index=readFileSync(path.join(dir,'index.html'),'utf8');
  const monitorSource=readFileSync(path.join(dir,'monitor.js'),'utf8');
  assert.match(index,/data-action="connect"/);
  assert.match(index,/data-action="panic"/);
  assert.doesNotMatch(index,/data-action="settings"/);
  assert.doesNotMatch(monitorSource,/data-input-tools|protectedPreview|viewer-layout|data-action="login-panel"/);
  const ui=await monitor({online:true,canLogin:true,status:'idle',setupStatus:null});
  await ui.clickCard('body');
  assert.ok(!ui.node('dialog').open);
  assert.deepEqual(ui.posts,[{url:'/api/ui/seats/seat-01/login',body:{expectedTaskId:null,leaseGeneration:42}}]);
});

test('quarantine exposes manual recovery only after the broker grants it for the current seat',async () => {
  const ui=await monitor({online:true,status:'idle',taskWakePhase:'quarantined',canLogin:false,canStartLogin:false});
  assert.equal(ui.cardButton('native-open'),undefined);
  await ui.clickCard();assert.deepEqual(ui.posts,[]);
  await ui.update({canLogin:true});
  assert.doesNotMatch(ui.cardButton('native-open'),/disabled/);
  await ui.click('native-open');
  assert.deepEqual(ui.posts,[{url:'/api/ui/seats/seat-01/login',body:{expectedTaskId:null,leaseGeneration:42}}]);
  await ui.update({nativeLogin:'active',nativeLoginOwner:true,leaseGeneration:43});
  assert.match(ui.cardPanel(),/原生接管中/);
  assert.doesNotMatch(ui.cardButton('native-return'),/disabled/);
  await ui.click('native-return');
  assert.deepEqual(ui.posts[1],{url:'/api/ui/seats/seat-01/login-return',body:{expectedTaskId:null,leaseGeneration:43}});
  await ui.update({online:false,nativeLogin:null,canStartLogin:false,canLogin:false});
  assert.equal(ui.cardButton('native-start'),undefined);
  await ui.update({canStartLogin:true,leaseGeneration:44});
  await ui.click('native-start');
  assert.deepEqual(ui.posts[2],{url:'/api/ui/seats/seat-01/start-login',body:{expectedTaskId:null,leaseGeneration:44}});
});

const shutdownTarget = {identityTag:'sha256-fixture-a',controllerInstance:'controller-a',controllerPid:5300,
  sessionId:7,agentPid:8300,agentStartUtcTicks:'639347671234567891'};
const shutdownReady = {online:true,taskId:null,status:'idle',setupStatus:null,sessionId:7,
  canShutdown:true,shutdownTarget,shutdownStatus:null,shutdownMessage:null};

test('power confirmation identifies the returned desktop and submits its exact witness only on explicit confirmation',async () => {
  const ui=await monitor(shutdownReady);
  assert.ok(ui.cardButton('shutdown'));
  assert.doesNotMatch(ui.cardButton('shutdown'),/disabled/);
  await ui.click('shutdown');
  assert.equal(ui.node('dialog').open,true);
  assert.match(ui.panel(),/工位 01/);
  assert.match(ui.panel(),/注销 Windows 会话 <strong>7<\/strong>/);
  assert.match(ui.panel(),/关闭其中所有程序。未保存的更改会丢失/);
  const first=ui.button('confirm-shutdown');
  await ui.click('close');
  assert.deepEqual(ui.posts,[]);
  await ui.click('shutdown');
  ui.dispatchClick('confirm-shutdown',ui.seat.id,first);await turn();
  assert.deepEqual(ui.posts,[],'a confirmation from a dismissed dialog does not confirm a later one');
  ui.onPost(()=>Object.assign(ui.seat,{online:false,status:'offline',sessionId:null,canShutdown:false,shutdownTarget:null,leaseGeneration:43}));
  await ui.click('confirm-shutdown');
  assert.deepEqual(ui.posts,[{url:'/api/ui/seats/seat-01/shutdown',body:{expectedTaskId:null,leaseGeneration:42,confirm:true,shutdownTarget}}]);
  assert.ok(!ui.node('dialog').open);
  assert.match(ui.cardButton('shutdown'),/disabled/);
});

test('shutdown stays unavailable for a busy, unverified, or unauthorized workstation',async () => {
  for (const changes of [{taskId:'busy',status:'running'},{status:'cleaning'},{reservedTaskId:'queued'},
    {taskWakePhase:'verifying'},{nativeLogin:'active'},{operatorSetup:true},{transitionPending:true},{shutdownStatus:'closing'},
    {canShutdown:undefined},{canShutdown:false},{shutdownTarget:null},{sessionId:99},
    {shutdownTarget:{...shutdownTarget,agentStartUtcTicks:'6393476712345678xx'}},
    {shutdownTarget:{...shutdownTarget,controllerInstance:''}},{shutdownTarget:{...shutdownTarget,agentPid:0}}]) {
    const ui=await monitor({...shutdownReady,...changes});
    assert.match(ui.cardButton('shutdown'),/disabled/);
    await ui.click('shutdown');await ui.click('confirm-shutdown');
    assert.ok(!ui.node('dialog').open);
    assert.deepEqual(ui.posts,[]);
  }
});

test('changes to the target, broker permission, or lease invalidate a shutdown confirmation',async () => {
  for (const diff of [{leaseGeneration:43},{taskId:'new'},{canShutdown:false},
    ...Object.entries(shutdownTarget).map(([key,value])=>({shutdownTarget:{...shutdownTarget,[key]:typeof value==='number'?value+1:value+'1'}}))]) {
    const ui=await monitor(shutdownReady);
    await ui.click('shutdown');
    const button=ui.button('confirm-shutdown');
    await ui.update(diff);
    assert.equal(ui.button('confirm-shutdown'),undefined);
    await ui.update({...shutdownReady,leaseGeneration:42});
    assert.equal(ui.button('confirm-shutdown'),undefined,'a stale confirmation stays invalid');
    ui.dispatchClick('confirm-shutdown',ui.seat.id,button);await turn();
    assert.deepEqual(ui.posts,[]);
  }
});

test('an in-flight shutdown displays verification progress and ignores duplicate confirmation clicks',async () => {
  const ui=await monitor(shutdownReady);
  let finish;
  ui.onPost(()=>new Promise(resolve=>{finish=resolve;}));
  await ui.click('shutdown');
  const button=ui.button('confirm-shutdown');
  ui.dispatchClick('confirm-shutdown',ui.seat.id,button);
  await turn();
  assert.match(ui.panel(),/工位 01 的 Windows 会话 7 正在注销/);
  ui.dispatchClick('confirm-shutdown',ui.seat.id,button);
  assert.equal(ui.posts.length,1);
  finish(Response.json({message:'未收到注销确认'},{status:503}));
  await turn();
  assert.match(ui.node('dialogError').textContent,/未收到注销确认/);
  assert.equal(ui.posts.length,1);
});
