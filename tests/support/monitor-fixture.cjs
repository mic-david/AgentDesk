'use strict';

// These UI contract tests use in-memory DOM and HTTP fixtures. No controller is contacted.
const assert = require('node:assert/strict');
const {readFileSync} = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const {setImmediate: nextTurn} = require('node:timers/promises');

const monitorFile = path.join(__dirname, '../../src/AgentDesk.Broker/wwwroot/monitor.js');
const monitorJs = readFileSync(monitorFile, 'utf8');
const operator = 'test-operator-tab';

// The monitor uses a simulated DOM and authenticated, in-memory HTTP replies.

class Element {
  constructor() {
    this.dataset = {};
    this.attributes = new Map();
    this.innerHTML = '';
    this.children = [];
    this.selectors = new Map();
    this.style = {setProperty() {}};
    this.classList = {toggle() {}, add() {}, remove() {}};
  }
  querySelector(selector) {
    if (selector === '#resolutionForm' && !this.innerHTML?.includes('id="resolutionForm"')) return null;
    if (!this.selectors.has(selector)) this.selectors.set(selector, new Element());
    return this.selectors.get(selector);
  }
  querySelectorAll(selector) {
    return selector === '.station' ? this.children.filter(c => c.className === 'station') : [];
  }
  insertBefore(child, reference) {
    this.children = this.children.filter(c => c !== child);
    const index = this.children.indexOf(reference);
    this.children.splice(index < 0 ? this.children.length : index, 0, child);
    child.parent = this;
  }
  remove() {if (this.parent) this.parent.children = this.parent.children.filter(child=>child !== this);}
  focus() {}
  select() {this.selected = true;}
  scrollIntoView() {}
  addEventListener() {}
  setAttribute(key,value) {this.attributes.set(key,value);}
  removeAttribute(key) {this.attributes.delete(key);}
  getAttribute(key) {return this.attributes.get(key) ?? null;}
  showModal() {this.open = true;}
  close() {this.open = false;}
  replaceChildren() {this.children = []; this.innerHTML = '';}
}

async function monitor(overrides = {}, layout = null) {
  const document = new Element();
  const seat = {
    id:'seat-01', name:'seat-01', taskId:null, leaseGeneration:42, displayGeneration:12, status:'offline',
    online:false, capabilities:[], previouslyEnrolled:true, sessionId:null, lastSessionId:7,
    setupStatus:'offline', setupMessage:null, operatorSetup:false, setupOwner:false, setupReclaimable:false,
    canStartLogin:true, nativeLogin:null, nativeLoginOwner:false, nativeLoginReclaimable:false, canLogin:false,
    ...overrides
  };
  const snapshot = {settings:{maxSeats:4,panic:false,allocationPaused:false}, seats:[seat], tasks:[], queue:[], events:[]};
  const posts = [];
  let brokerAfterPost = () => {};
  let integrationReply = () => Response.json({});
  const integrationGets = [], copied = [], downloads = [];
  const node = key => document.getElementById(key);
  const handlers = new Map();
  document.getElementById = id => document.querySelector('#' + id);
  document.createElement = tag => {
    const el = new Element();
    if (tag === 'a') el.click = () => downloads.push({url:el.href,filename:el.download});
    return el;
  };
  document.addEventListener = (type, handler) => handlers.set(type,handler);
  const storage = new Map(layout ? [['agentdesk.layout.v1',JSON.stringify(layout)]] : []);
  const context = vm.createContext({
    window:{innerWidth:1440,location:{hash:''},addEventListener(){}}, document,
    localStorage:{getItem:key=>storage.get(key) || null,setItem:(key,value)=>storage.set(key,value)},
    sessionStorage:{getItem(key){return key === 'agentdesk.operator' ? operator : null;}},
    URLSearchParams, URL, Headers, AbortSignal, Blob,
    navigator:{clipboard:{async writeText(value){copied.push(value);}}},
    setTimeout(){return 1;}, clearTimeout(){},
    async fetch(url, options) {
      assert.equal(options.headers.get('X-AgentDesk-UI'), operator);
      assert.equal(options.redirect, 'error');
      if (url === '/api/state') return Response.json(snapshot);
      if (url === '/api/ui/agent-integration') {integrationGets.push(url); return integrationReply();}
      if (url === '/api/ui/compatibility') return Response.json({
        report:{filename:'AgentDesk-Compatibility-Report.json',text:'{"sanitized":true}'},
        prompt:{filename:'agentdesk-local-adaptation-prompt.zh-CN.txt',text:'local adaptation prompt'}
      });
      assert.equal(options.method, 'POST');
      assert.equal(options.headers.get('Content-Type'), 'application/json');
      const request = {url,body:JSON.parse(options.body)};
      posts.push(request);
      const reply = await brokerAfterPost(request);
      return reply instanceof Response ? reply : Response.json({ok:true});
    }
  });
  vm.runInContext(monitorJs, context, {filename:monitorFile});
  await nextTurn();
  assert.equal(vm.runInContext('state.online', context), true, 'first authenticated snapshot was accepted');

function cardPanel(key = seat.id) {
  const card = cards().find(c => c.dataset.seat === key);
  if (!card) return '';
  return ['.pill','.task-name','.agent-line > span','.tile-note','.seat-actions','.seat-options-body','.pick-status'].map(selector => {
    const el = card.querySelector(selector);
    return (el.textContent || '') + (el.innerHTML || '');
  }).join('\n');
}

function cardMarkup(selector,key=seat.id) {
  return cards().find(c=>c.dataset.seat===key)?.querySelector(selector).innerHTML || '';
}

function markupButton(markup,action,key) {
  return [...markup.matchAll(/<button\b[^>]*>/g)].map(m=>m[0]).find(tag=>
    tag.includes(`data-action="${action}"`) && (key == null || tag.includes(`data-id="${key}"`)));
}

function cardButton(action,key=seat.id) {return markupButton(cardPanel(key),action,key);}

function dispatchClick(action, key = seat.id, stamped) {
  const tag = stamped ?? (node('dialog').open ? markupButton(panel(),action,key) : null) ??
    cardButton(action,key) ?? markupButton(node('tasks').innerHTML,action,key) ??
    markupButton(node('integrationBody').innerHTML,action,key) ?? markupButton(node('compatibilityBanner').innerHTML,action,key);
  const dataset = {action,id:key};
  for (const [,name,value] of (tag || '').matchAll(/\bdata-([a-z]+)="([^"]*)"/g)) dataset[name]=value;
  const button = {dataset,disabled:false,closest(selector){return selector==='[data-action]'?this:null;}};
  // Even detached or stale controls reach the real delegated handler. Its guard must reject them.
  handlers.get('click')({target:button});
}

  async function click(action, key = seat.id) {
    dispatchClick(action, key);
    await nextTurn();
    assert.equal(vm.runInContext('state.busy',context), false, 'action and refresh settled');
  }
  const panel = () => document.getElementById('dialogBody').innerHTML;
  function button(action) {
    return panel().match(new RegExp('<button\\b[^>]*\\bdata-action="' + action + '"[^>]*>'))?.[0];
  }
  async function update(fields) {
    Object.assign(seat, fields);
    await poll();
  }
  const poll = () => vm.runInContext('refresh()',context);
  const cards = () => document.getElementById('wall').querySelectorAll('.station');
  const wallOrder = () => cards().map(card=>card.dataset.seat);
  function moveLeft(seatId) {
    const card = cards().find(c=>c.dataset.seat===seatId);
    const target = {closest:()=>card,matches:selector=>selector==='.seat-title'};
    handlers.get('keydown')({key:'ArrowLeft',altKey:true,target,preventDefault(){}});
  }
  async function submitResolution(width,height,frameBuffer) {
    document.getElementById('newWidth').valueAsNumber = width;
    document.getElementById('newHeight').valueAsNumber = height;
    const checkbox = panel().match(/<input id="frameBufferRedirection"[^>]*>/)?.[0];
    if (checkbox) document.getElementById('frameBufferRedirection').checked = frameBuffer ?? /\bchecked\b/.test(checkbox);
    handlers.get('submit')({target:{id:'resolutionForm'},preventDefault(){}});
    await nextTurn();
  }
  function clickCard(target='screen',key=seat.id) {
    const card=cards().find(c=>c.dataset.seat===key);
    if (!card) throw new Error('missing card '+key);
    const screen=card.querySelector('[data-screen]');
    const eventTarget=target==='screen'?screen:new Element();
    eventTarget.closest=selector=>{
      if (selector==='.station') return card;
      if (selector==='[data-action]' && target==='screen') return screen;
      const region = target==='cleanup-help' ? '.cleanup-controls' : target==='cleanup-note' ? '.cleanup-pending .tile-note' : null;
      return region && selector.split(',').includes(region) ? eventTarget : null;
    };
    handlers.get('click')({target:eventTarget,preventDefault(){}});
    return nextTurn();
  }
  function changeClient(value) {handlers.get('change')({target:{id:'integrationClient',value}});}
  return {seat,snapshot,posts,click,dispatchClick,clickCard,panel,button,cardPanel,cardMarkup,cardButton,update,poll,wallOrder,moveLeft,submitResolution,
    control:action=>document.querySelector('[data-action="'+action+'"]'),
    onIntegration(fn){integrationReply=fn;},integrationGets,copied,downloads,changeClient,
    node:key=>document.getElementById(key),
    poolSummary:()=>document.getElementById('poolSummary').innerHTML,
    onPost(fn){brokerAfterPost = fn;}};
}

module.exports = {monitor};
