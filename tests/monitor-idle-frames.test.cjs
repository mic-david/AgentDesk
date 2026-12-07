'use strict';

// Run in AgentDesk: node --test tests/monitor-idle-frames.test.cjs
// The production stream manager runs against in-memory screens, a fake clock and deferred HTTP replies.
const {test} = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const {setImmediate: nextTurn} = require('node:timers/promises');

const filename = path.join(__dirname, '../src/AgentDesk.Broker/wwwroot/frames.js');
const source = fs.readFileSync(filename,'utf8');

class Element {
  constructor() {
    this.attributes = new Map();
    this.listeners = new Map();
    this.clientLeft = 0;
    this.clientTop = 0;
    this.style = {};
    this.isConnected = true;
  }
  setAttribute(key,value) {this.attributes.set(key,value);}
  getAttribute(key) {return this.attributes.get(key) ?? null;}
  removeAttribute(key) {this.attributes.delete(key);}
  addEventListener(type,handler) {this.listeners.set(type,handler);}
  getBoundingClientRect() {return {left:10,top:10,width:640,height:400,right:650,bottom:410};}
}

class Screen extends Element {
  constructor(seatId) {
    super();
    this.dataset = {screen:seatId,task:''};
    this.parts = new Map(['img','.frame-status','.mini-label','.frame-pointer'].map(key=>[key,new Element()]));
  }
  querySelector(selector) {return this.parts.get(selector);}
  get image() {return this.querySelector('img');}
}

function monitor(t, decode=async()=>{}) {
  const wall = new Screen('seat-02');
  const screens = [wall];
  const requests = [], revoked = [], stale = [];
  let now = 10000, nextImage = 0;
  const window = {innerWidth:1440,innerHeight:900};
  const context = vm.createContext({
    window, document:{
      hidden:false, addEventListener(){},removeEventListener(){},
      querySelectorAll(query) {return query === '[data-screen]' ? screens : [];}
    },
    Date:{now:()=>now}, setTimeout:()=>1, clearTimeout(){}, AbortController, URLSearchParams,
    URL:{createObjectURL:()=>'blob:fixture-'+(++nextImage),revokeObjectURL:url=>revoked.push(url)},
    Image:class {constructor(){this.naturalWidth=1280;this.naturalHeight=800;}decode(){return decode();}},
    fetch:(url,options)=>new Promise(resolve=>requests.push({url:new URL(url,'http://fixture.invalid'),options,resolve}))
  });
  vm.runInContext(source,context,{filename});
  t.after(()=>window.AgentDeskFrames.dispose());
  const seat = {
    id:'seat-02', online:true, status:'idle', sessionId:4, taskId:null, leaseGeneration:9, displayGeneration:3,
    capabilities:['screenshot','mouse_pos','keyboard_type']
  };
  const connection = {online:true,uiToken:'tab-token',onStale:()=>stale.push(true)};
  const seats = [seat];
  function addSeat(id) {
    const screen = new Screen(id);
    screens.push(screen);
    seats.push({...seat,id});
    return screen;
  }
  function sync(changes={}, view={}) {
    Object.assign(seat,changes);
    Object.assign(connection,view);
    for (const screen of screens) {
      screen.dataset.task = seats.find(s => s.id === screen.dataset.screen).taskId ?? '';
    }
    window.AgentDeskFrames.sync({...connection,seats:seats.map(s=>({...s}))});
  }
  async function reply(index, generation=3, headers={}) {
    // Even an already-aborted request may complete in this fixture, testing the stale-result fence.
    requests[index].resolve(new Response(Uint8Array.of(0xff,0xd8,0xff,0xd9),{headers:{
      'Content-Type':'image/jpeg', 'X-Display-Generation':String(generation),
      'X-Capture-Width':'1280','X-Capture-Height':'800',...headers
    }}));
    await nextTurn();
  }
  function advance(ms) {now+=ms;sync();}
  return {wall,addSeat,sync,advance,reply,requests,revoked,stale};
}

test('idle seat preview fetches one read-only frame every two seconds',async t=>{
  const h=monitor(t);
  h.sync();
  assert.equal(h.requests.length,1);
  const {url,options}=h.requests[0];
  assert.equal(url.pathname,'/api/ui/seats/seat-02/frame');
  assert.equal(url.searchParams.get('expectedTaskId'),'');
  assert.equal(url.searchParams.get('leaseGeneration'),'9');
  assert.equal(options.headers['X-AgentDesk-UI'],'tab-token');
  await h.reply(0);
  assert.equal(h.wall.image.hidden,false);
  assert.match(h.wall.querySelector('.mini-label').textContent,/1280 × 800 · 只读预览/);
  assert.equal(h.wall.listeners.size,0);
  h.advance(1999);
  assert.equal(h.requests.length,1);
  h.advance(1);
  assert.equal(h.requests.length,2);
  assert.ok(h.requests.every(r=>r.url.pathname.endsWith('/frame') && (r.options.method || 'GET')==='GET'));
});

test('assignment, ownership, session and display changes invalidate old frames and outstanding work',async t=>{
  const h=monitor(t);
  h.sync();
  h.sync({taskId:'job',leaseGeneration:10,status:'running'});
  assert.equal(h.requests[0].options.signal.aborted,true);
  assert.equal(h.requests[1].url.searchParams.get('expectedTaskId'),'job');
  assert.equal(h.requests[1].url.searchParams.get('leaseGeneration'),'10');
  await h.reply(0);
  assert.equal(h.wall.image.hidden,true);
  await h.reply(1);
  const active=h.wall.image.getAttribute('src');
  assert.ok(active);
  h.sync({status:'manual',manualOwner:false,leaseGeneration:11});
  assert.ok(h.revoked.includes(active));
  assert.equal(h.wall.image.hidden,true);
  await h.reply(2);
  h.sync({manualOwner:true,sessionId:6,displayGeneration:4});
  assert.equal(h.wall.image.hidden,true);
  await h.reply(3,3);
  assert.equal(h.wall.image.hidden,true);
  assert.equal(h.stale.length,1);
  h.advance(2500);
  await h.reply(4,4);
  assert.equal(h.wall.image.hidden,false);
  h.sync({}, {online:false});
  assert.equal(h.wall.image.hidden,true);
  h.sync({}, {online:true});
  assert.equal(h.wall.image.hidden,true);
  assert.equal(h.requests.length,6);
});

test('login and startup reservations suppress capture and discard images already in flight',async t=>{
  const h=monitor(t);
  h.sync();
  await h.reply(0);
  h.advance(2000);
  h.sync({}, {pendingLoginSeat:'seat-02'});
  assert.equal(h.wall.image.hidden,true);
  assert.equal(h.requests[1].options.signal.aborted,true);
  for(const nativeLogin of ['opening','active','checking','needs_attention']) {
    h.sync({nativeLogin},{pendingLoginSeat:null});
    assert.equal(h.wall.image.getAttribute('src'),null);
  }
  await h.reply(1);
  assert.equal(h.wall.image.hidden,true);
  h.sync({nativeLogin:null,operatorSetup:true,canStartLogin:true,setupStatus:null});
  h.sync({operatorSetup:true,setupStatus:'waiting_setup'});
  h.sync({operatorSetup:false,setupStatus:'requested'});
  h.sync({operatorSetup:false,setupStatus:'starting'});
  h.sync({setupStatus:null}, {pendingStartupSeat:'seat-02'});
  h.sync({online:false}, {pendingStartupSeat:null});
  assert.equal(h.requests.length,2);
  h.sync({online:true,capabilities:[]});
  assert.equal(h.requests.length,2);
  h.sync({capabilities:['screenshot'],reservedTaskId:'next'});
  assert.equal(h.requests.length,2);
  h.sync({reservedTaskId:null,leaseGeneration:12});
  assert.equal(h.requests.length,3);
  assert.equal(h.requests[2].url.searchParams.get('leaseGeneration'),'12');
});

test('task wake fences in-flight frames and all native phases stay read-only',async t=>{
  const h=monitor(t);
  h.sync({taskId:'job',status:'manual',manualOwner:true});
  await h.reply(0);
  const image=h.wall.image.getAttribute('src');
  assert.ok(image);
  assert.equal(h.wall.listeners.size,0);
  h.advance(1500);
  h.sync({taskWakeTaskId:'wake-task'});
  assert.ok(h.revoked.includes(image));
  assert.ok(h.requests[1].options.signal.aborted);
  assert.equal(h.wall.image.getAttribute('src'),null);
  await h.reply(1);
  for (const phase of ['reserved','starting','verifying','unlocking','blocked','quarantined','future-phase']) {
    h.sync({taskWakeTaskId:null,taskWakePhase:phase});
    h.advance(2500);
    assert.equal(h.requests.length,2,phase);
    assert.equal(h.wall.image.getAttribute('src'),null,phase);
    const message=h.wall.querySelector('.frame-status').textContent;
    if (phase==='starting') {
      assert.match(message,/启动/);
      assert.doesNotMatch(message,/密码框|已打开|已显示/);
    }
    if (phase==='blocked' || phase==='quarantined') assert.match(message,/核验/);
  }
  h.sync({taskWakePhase:null,taskWakeTaskId:'wake-task'}, {taskWakeMessage:()=>'等待服务端核验'});
  assert.equal(h.wall.querySelector('.frame-status').textContent,'等待服务端核验');
  assert.equal(h.requests.length,2);
  h.sync({taskWakeTaskId:null});
  assert.equal(h.requests.length,3);
  assert.equal(h.wall.image.getAttribute('src'),null);
  await h.reply(2);
  assert.ok(h.wall.image.getAttribute('src'));
  assert.equal(h.wall.listeners.size,0);
  assert.ok(h.requests.every(r=>r.url.pathname.endsWith('/frame') && (r.options.method || 'GET')==='GET'));
});

test('a native takeover stops only the affected preview while another seat keeps refreshing',async t=>{
  const h=monitor(t);
  const other=h.addSeat('seat-03');
  h.sync();
  assert.equal(h.requests.length,2);
  assert.equal(h.requests[1].url.pathname,'/api/ui/seats/seat-03/frame');
  await h.reply(0);
  await h.reply(1);
  const before=other.image.getAttribute('src');
  assert.ok(before);
  h.sync({nativeLogin:'active'});
  assert.equal(h.wall.image.getAttribute('src'),null);
  assert.match(h.wall.querySelector('.frame-status').textContent,/接管/);
  assert.doesNotMatch(h.wall.querySelector('.frame-status').textContent,/登录/);
  assert.equal(other.image.getAttribute('src'),before);
  h.advance(2000);
  assert.equal(h.requests.length,3);
  assert.equal(h.requests[2].url.pathname,'/api/ui/seats/seat-03/frame');
  await h.reply(2);
  assert.notEqual(other.image.getAttribute('src'),before);
});

test('a read-only cursor follows captured coordinates and clears on missing or disabled samples',async t=>{
  const h=monitor(t);
  const pointer=h.wall.querySelector('.frame-pointer');
  h.sync({showCursor:true});
  await h.reply(0,3,{'X-Cursor-X':'320','X-Cursor-Y':'200'});
  assert.equal(pointer.hidden,false);
  assert.equal(pointer.style.left,'160px');
  assert.equal(pointer.style.top,'100px');
  h.advance(2000);
  await h.reply(1);
  assert.equal(pointer.hidden,true);
  h.sync({showCursor:false});
  await h.reply(2,3,{'X-Cursor-X':'320','X-Cursor-Y':'200'});
  assert.equal(h.wall.image.hidden,false);
  assert.equal(pointer.hidden,true);
});

test('wake invalidates a decoded-image URL immediately, even while image decode is pending',async t=>{
  let finishDecode;
  const h=monitor(t,()=>new Promise(resolve=>{finishDecode=resolve;}));
  h.sync();
  await h.reply(0);
  assert.equal(typeof finishDecode,'function');
  h.sync({taskWakePhase:'starting'});
  assert.deepEqual(h.revoked,['blob:fixture-1']);
  assert.equal(h.wall.image.getAttribute('src'),null);
  finishDecode();
  await nextTurn();
  assert.deepEqual(h.revoked,['blob:fixture-1']);
  assert.equal(h.wall.image.getAttribute('src'),null);
  assert.equal(h.requests.length,1);
});

test('shutdown immediately fences that preview while other seats keep reading frames',async t=>{
  const h=monitor(t);
  const other=h.addSeat('seat-03');
  h.sync();
  await h.reply(0);await h.reply(1);
  assert.equal(other.image.hidden,false);
  h.advance(2000);
  h.sync({}, {pendingShutdownSeat:'seat-02'});
  assert.ok(h.requests[2].options.signal.aborted);
  assert.equal(h.wall.image.hidden,true);
  assert.equal(other.image.hidden,false);
  await h.reply(2);
  h.sync({shutdownStatus:'closing'},{pendingShutdownSeat:null});
  assert.equal(h.wall.image.getAttribute('src'),null);
  h.sync({shutdownStatus:'needs_attention',shutdownMessage:'会话仍待核实'});
  assert.equal(h.wall.querySelector('.frame-status').textContent,'会话仍待核实');
  h.sync({online:false,shutdownStatus:null});
  assert.equal(h.requests.length,4,'the closing seat never fetched another frame');
});
