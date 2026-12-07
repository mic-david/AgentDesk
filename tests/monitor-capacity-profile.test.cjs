'use strict';

const {test} = require('node:test');
const assert = require('node:assert/strict');
const {monitor} = require('./support/monitor-fixture.cjs');

const id = index => 'seat-' + String(index).padStart(2,'0');
function managedSeat(template,index) {
  return {...template,id:id(index),name:id(index),setupStatus:'unprovisioned',previouslyEnrolled:false,online:false,
    sessionId:null,lastSessionId:null,initialWidth:1280,initialHeight:800,canConfigureInitialResolution:true};
}

test('4→6→2→6 materializes broker slots, preserves layout order, and keeps occupied retirees visible',async () => {
  const layout = {order:[id(4),id(1),id(2),id(3)],sizes:{}};
  const ui = await monitor({},layout);
  const items = Array.from({length:6},(_,i)=>managedSeat(ui.seat,i+1));
  items[0].online=true; items[0].status='idle';
  ui.snapshot.seats=items.slice(0,4);
  Object.assign(ui.snapshot.settings,{maxSeats:4,capacityLimit:16});
  await ui.poll();
  assert.deepEqual(ui.wallOrder(),layout.order);
  await ui.click('increase');
  assert.equal(ui.posts.at(-1).body.maxSeats,5);
  assert.deepEqual(ui.wallOrder(),layout.order,'POST success alone must not invent slots');
  ui.snapshot.settings.maxSeats=6;ui.snapshot.seats=items;
  await ui.poll();
  assert.deepEqual(ui.wallOrder(),[id(4),id(1),id(2),id(3),id(5),id(6)]);
  assert.match(ui.poolSummary(),/1 \/ 6/);
  assert.ok(!ui.node('dialog').open);
  assert.doesNotMatch(ui.cardButton('native-start',id(6)),/disabled/);

  ui.snapshot.settings.maxSeats=2;
  for (const seat of items.slice(2)) seat.retiring=true;
  Object.assign(items[3],{taskId:'held',status:'manual'});
  items[4].nativeLogin='active';
  items[5].setupStatus='starting';
  await ui.poll();
  assert.deepEqual(ui.wallOrder(),[id(4),id(1),id(2),id(5),id(6)]);
  assert.match(ui.poolSummary(),/3 个工位正在收缩/);
  Object.assign(items[3],{taskId:null,status:'offline'});
  items[4].nativeLogin=null; items[5].setupStatus='unprovisioned';
  await ui.poll();
  assert.deepEqual(ui.wallOrder(),[id(1),id(2)]);
  ui.moveLeft(id(2));
  assert.deepEqual(ui.wallOrder(),[id(2),id(1)]);
  ui.snapshot.settings.maxSeats=6;
  for (const seat of items) seat.retiring=false;
  await ui.poll();
  assert.deepEqual(ui.wallOrder(),[id(4),id(2),id(1),id(3),id(5),id(6)]);
});

test('explicit controller whitelist bounds both the stepper and guarded capacity command',async () => {
  const ui=await monitor();
  ui.snapshot.seats=[ui.seat,{...ui.seat,id:id(2)}];
  Object.assign(ui.snapshot.settings,{maxSeats:2,capacityLimit:2});
  await ui.poll();
  assert.equal(ui.control('increase').disabled,true);
  assert.match(ui.control('increase').title,/允许 1 至 2 个工位/);
  await ui.click('increase');
  assert.deepEqual(ui.posts,[]);
  await ui.click('decrease');
  assert.deepEqual(ui.posts.at(-1),{url:'/api/ui/settings',body:{maxSeats:1}});
  ui.snapshot.seats=[];
  Object.assign(ui.snapshot.settings,{maxSeats:0,capacityLimit:0});
  await ui.poll();await ui.click('increase');await ui.click('decrease');
  assert.equal(ui.posts.length,1);
});

test('seat 04 can save its low-resource startup profile without starting, resizing, or changing another seat',async () => {
  const ui=await monitor({id:id(4),name:id(4),initialWidth:1280,initialHeight:800,enableFrameBufferRedirection:false,canConfigureInitialResolution:true,
    setupStatus:'waiting_setup',operatorSetup:true,setupOwner:true});
  const other=managedSeat(ui.seat,2);
  ui.snapshot.seats.push(other);await ui.poll();
  assert.ok(!ui.node('dialog').open);
  assert.match(ui.cardPanel(),/下次启动分辨率/);
  assert.match(ui.cardPanel(),/1280 × 800/);
  await ui.click('initial-resolution');
  assert.match(ui.panel(),/800 × 600（低资源）/);
  assert.match(ui.panel(),/下次创建桌面连接/);
  await ui.submitResolution(799,600);await ui.submitResolution(800,2161);await ui.submitResolution(1000.5,800);
  assert.deepEqual(ui.posts,[]);
  ui.onPost(({body})=>Object.assign(ui.seat,{initialWidth:body.initialWidth,initialHeight:body.initialHeight,
    enableFrameBufferRedirection:body.enableFrameBufferRedirection,leaseGeneration:ui.seat.leaseGeneration+1}));
  await ui.submitResolution(800,600);
  assert.deepEqual(ui.posts,[{url:'/api/ui/seats/seat-04/settings',body:{expectedTaskId:null,leaseGeneration:42,initialWidth:800,initialHeight:600,enableFrameBufferRedirection:false}}]);
  assert.ok(!ui.node('dialog').open);
  assert.match(ui.cardPanel(),/800 × 600/);
  assert.equal(other.initialWidth,1280);assert.equal(other.initialHeight,800);
  assert.equal(ui.seat.online,false);
  assert.doesNotMatch(ui.cardButton('native-start'),/disabled/);
  await ui.click('initial-resolution');
  await ui.submitResolution(3840,2160,true);
  assert.equal(ui.posts.at(-1).body.leaseGeneration,43);
  assert.equal(ui.posts.at(-1).body.initialWidth,3840);
  assert.equal(ui.posts.at(-1).body.enableFrameBufferRedirection,true);
  await ui.click('initial-resolution');
  assert.match(ui.panel(),/id="frameBufferRedirection" type="checkbox" checked/);
  await ui.submitResolution(800,600);
  assert.equal(ui.posts.at(-1).body.enableFrameBufferRedirection,true,'a saved true setting survives a size-only edit');
});

test('startup profile edits require current task, ownership, idle state, and controller capability',async () => {
  const ui=await monitor({initialWidth:1280,initialHeight:800,canConfigureInitialResolution:true});
  await ui.click('initial-resolution');
  await ui.update({leaseGeneration:43,taskId:'new-owner',status:'running',canConfigureInitialResolution:false});
  assert.match(ui.panel(),/重新操作/);
  await ui.submitResolution(800,600);
  assert.deepEqual(ui.posts,[]);
  await ui.click('close');
  await ui.update({taskId:null,setupStatus:'waiting_setup',operatorSetup:true,setupOwner:false});
  assert.match(ui.cardButton('initial-resolution'),/disabled/);
  await ui.click('initial-resolution');
  assert.ok(!ui.node('dialog').open);
  assert.deepEqual(ui.posts,[]);
  await ui.update({setupStatus:'starting',setupOwner:true,canConfigureInitialResolution:false});
  assert.match(ui.cardButton('initial-resolution'),/disabled/);
  await ui.update({setupStatus:null,operatorSetup:false,nativeLogin:'active'});
  assert.match(ui.cardButton('initial-resolution'),/disabled/);
  await ui.update({nativeLogin:null,canConfigureInitialResolution:false});
  assert.match(ui.cardButton('initial-resolution'),/disabled/);
});

test('connected controller retains the live resize route with current dimensions and lease',async () => {
  const ui=await monitor({online:true,status:'idle',setupStatus:null,width:1600,height:900,initialWidth:1280,initialHeight:800,
    canConfigureInitialResolution:false,capabilities:['resize','screenshot']});
  assert.equal(ui.cardButton('initial-resolution'),undefined);
  await ui.click('resolution');
  assert.match(ui.panel(),/当前桌面的画面/);
  assert.doesNotMatch(ui.panel(),/共享帧缓冲/);
  assert.match(ui.panel(),/value="1600"/);
  await ui.submitResolution(1920,1080);
  assert.deepEqual(ui.posts,[{url:'/api/ui/seats/seat-01/resolution',body:{expectedTaskId:null,leaseGeneration:42,width:1920,height:1080}}]);
});
