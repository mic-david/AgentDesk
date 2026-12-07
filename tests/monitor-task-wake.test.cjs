'use strict';

const {test} = require('node:test');
const assert = require('node:assert/strict');
const {monitor} = require('./support/monitor-fixture.cjs');

const pending = {id:'pending', status:'queued', title:'整理销售记录', agentName:'报表助手', capabilities:[]};
const waiting = {id:'waiting', status:'queued', title:'整理预算', agentName:'财务助手', capabilities:[]};

async function reserved() {
  const ui = await monitor();
  ui.snapshot.tasks.push({...pending}, {...waiting});
  ui.snapshot.queue.push(pending.id, waiting.id);
  await ui.update({taskWakeTaskId:pending.id, reservedTaskId:pending.id, taskWakePhase:'reserved', setupStatus:'requested'});
  return ui;
}

function assertWakeControlsFenced(ui) {
  const screen=ui.node('wall').children[0].querySelector('[data-screen]');
  assert.ok(screen.disabled);
  assert.doesNotMatch(ui.cardPanel(),/data-action="native-(?:open|start|return)"/);
  assert.ok(!ui.node('dialog').open);
}

test('a queued reservation moves to ongoing work and identifies its agent and seat',async ()=>{
  const ui=await reserved();
  const tasks=ui.node('tasks'), queue=ui.node('queue'), card=ui.node('wall').children[0];
  assert.match(tasks.innerHTML,/整理销售记录/);
  assert.match(tasks.innerHTML,/报表助手/);
  assert.match(tasks.innerHTML,/seat-01/);
  assert.match(tasks.innerHTML,/已预留工位/);
  assert.match(tasks.innerHTML,/data-action="cancel-queue"/);
  assert.doesNotMatch(tasks.innerHTML,/整理预算/);
  assert.match(queue.innerHTML,/整理预算/);
  assert.doesNotMatch(queue.innerHTML,/整理销售记录/);
  assert.equal(ui.node('queueCount').textContent,1);
  assert.equal(ui.node('runningCount').textContent,0);
  assert.equal(card.querySelector('.task-name').textContent,pending.title);
  assert.equal(card.querySelector('.agent-line > span').textContent,pending.agentName);
  assertWakeControlsFenced(ui);
  assert.match(ui.cardPanel(),/已预留工位/);

  await ui.update({taskWakePhase:'starting',setupStatus:'starting'});
  assert.match(ui.cardPanel(),/如 Windows 提示登录/);
  assert.doesNotMatch(ui.cardPanel(),/已打开登录窗口|已解锁，返回监控|data-action="native-/);
  assertWakeControlsFenced(ui);
  assert.equal(ui.posts.length,0);
  await ui.update({taskWakePhase:'unlocking',nativeLogin:'active',canLogin:true});
  assertWakeControlsFenced(ui);
  assert.match(ui.cardPanel(),/核验通过后任务会自动继续/);
  assert.doesNotMatch(ui.cardPanel(),/返回监控|data-action="native-/);
  await ui.update({taskWakePhase:'verifying',nativeLogin:null});
  assert.match(tasks.innerHTML,/正在核验桌面/);
});

test('blocked and canceled reservations show the reported reason and quarantine without a login action',async ()=>{
  const ui=await reserved();
  await ui.update({taskWakePhase:'blocked', setupStatus:'waiting_setup', taskWakeMessage:'无法核实 <fixture>。'});
  assert.match(ui.cardPanel(),/工位准备受阻/);
  assert.match(ui.cardPanel(),/无法核实 &lt;fixture&gt;/);
  await ui.click('cancel-queue',pending.id);
  ui.onPost(()=>{
    ui.snapshot.tasks[0].status='ended';
    ui.snapshot.queue.shift();
    Object.assign(ui.seat,{taskWakePhase:'quarantined',taskWakeTaskId:null,reservedTaskId:null,
      online:true,status:'idle',taskWakeMessage:'先前请求已撤销。'});
  });
  await ui.click('confirm-cancel',pending.id);
  assert.deepEqual(ui.posts,[{url:'/api/ui/queue/pending/cancel',body:{}}]);
  assert.doesNotMatch(ui.node('tasks').innerHTML,/整理销售记录/);
  const card=ui.node('wall').children[0];
  assert.equal(card.querySelector('.pill').textContent,'工位待核实');
  assertWakeControlsFenced(ui);
  assert.doesNotMatch(card.querySelector('.task-name').textContent,/空闲|整理销售记录/);
  assert.equal(ui.posts.length,1);
  assert.match(ui.cardPanel(),/暂时无法分配任务/);
  assert.doesNotMatch(ui.cardPanel(),/已解锁，返回监控|data-action="login-panel"/);
});

test('an assigned ready task resumes the ordinary UI without acknowledgment',async ()=>{
  const ui=await reserved();
  ui.snapshot.tasks[0].status='running';
  ui.snapshot.tasks[0].seatId=ui.seat.id;
  ui.snapshot.queue.shift();
  await ui.update({taskId:pending.id,taskWakePhase:null,taskWakeTaskId:null,reservedTaskId:null,setupStatus:null,
    online:true,status:'running',leaseGeneration:43});
  assert.match(ui.node('tasks').innerHTML,/执行中/);
  assert.doesNotMatch(ui.node('tasks').innerHTML,/已预留|取消等待工位/);
  assert.equal(ui.node('runningCount').textContent,1);
  assert.ok(!ui.node('dialog').open);
  assert.doesNotMatch(ui.cardButton('pause'),/disabled/);
  assert.ok(ui.cardButton('end'));
  assert.equal(ui.posts.length,0);
});

test('a legacy preemption reservation stays in the ordinary queue',async ()=>{
  const ui=await monitor({reservedTaskId:pending.id});
  ui.snapshot.tasks.push({...pending});
  ui.snapshot.queue.push(pending.id);
  await ui.poll();
  assert.doesNotMatch(ui.node('tasks').innerHTML,/整理销售记录/);
  assert.match(ui.node('queue').innerHTML,/已预留工位 01/);
  assert.match(ui.node('queue').innerHTML,/<button[^>]*data-action="select"[^>]* disabled/);
  assert.ok(!ui.node('dialog').open);
  assert.deepEqual(ui.posts,[]);
});

async function queuedWithTarget(occupied=false) {
  const ui=await monitor({online:true,sessionId:7,setupStatus:null,canLogin:true,canStartLogin:false,
    status:occupied?'running':'idle',taskId:occupied?'outgoing':null});
  ui.snapshot.tasks.push({...pending});
  ui.snapshot.queue.push(pending.id);
  if (occupied) ui.snapshot.tasks.push({id:'outgoing',title:'原任务',status:'running',seatId:ui.seat.id,capabilities:['checkpoint']});
  await ui.poll();
  await ui.click('select',pending.id);
  assert.match(ui.node('selectionInstruction').innerHTML,/选择工位/);
  await ui.click('pick',ui.seat.id);
  assert.equal(ui.node('dialog').open,true);
  assert.deepEqual(ui.posts,[],'selecting a target must not open its desktop or change queue ownership');
  return ui;
}

test('queue selection assigns only the selected idle seat with its current lease',async ()=>{
  const ui=await queuedWithTarget();
  assert.doesNotMatch(ui.button('assign'),/disabled/);
  await ui.click('assign',pending.id);
  assert.deepEqual(ui.posts,[{url:'/api/ui/preempt',body:{
    incomingTaskId:pending.id,seatId:ui.seat.id,expectedTaskId:null,leaseGeneration:42,mode:'assign'}}]);
  assert.ok(!ui.node('dialog').open);
});

test('queue preemption retains the checkpoint route and the separate destructive confirmation',async ()=>{
  for (const mode of ['checkpoint','end']) {
    const ui=await queuedWithTarget(true);
    assert.doesNotMatch(ui.button('checkpoint'),/disabled/);
    assert.ok(ui.button('replace'));
    if (mode==='end') {
      await ui.click('replace',pending.id);
      assert.deepEqual(ui.posts,[]);
      assert.ok(ui.button('confirm-replace'));
      await ui.click('confirm-replace',pending.id);
    } else {
      await ui.click('checkpoint',pending.id);
    }
    assert.deepEqual(ui.posts,[{url:'/api/ui/preempt',body:{
      incomingTaskId:pending.id,seatId:ui.seat.id,expectedTaskId:'outgoing',leaseGeneration:42,mode}}]);
  }
});

test('queue confirmation expires when the selected seat lease changes',async ()=>{
  const ui=await queuedWithTarget(true);
  await ui.click('replace',pending.id);
  await ui.update({taskId:'different-task',leaseGeneration:43});
  assert.match(ui.panel(),/重新操作/);
  assert.equal(ui.button('confirm-replace'),undefined);
  await ui.click('confirm-replace',pending.id);
  assert.deepEqual(ui.posts,[]);
});
