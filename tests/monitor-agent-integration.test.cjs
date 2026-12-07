'use strict';

const {test} = require('node:test');
const assert = require('node:assert/strict');
const {setImmediate: turn} = require('node:timers/promises');
const {monitor} = require('./support/monitor-fixture.cjs');

const data = {
  mcpAvailable:true,prompt:{filename:'prompt.txt',text:'请在工位完成 <校对>，结束后上报。\n保留源文件。'},
  configurations:[
    {id:'claude',label:'Claude Desktop',filename:'claude_desktop_config.json',format:'JSON',text:'{"command":"C:\\\\本机路径\\\\AgentDesk.Mcp.exe"}'},
    {id:'codex',label:'Codex',filename:'config.toml',format:'TOML',text:'[mcp_servers.agentdesk]\ncommand = "MCP & 桌面"'}
  ]
};

test('the home panel retrieves actual local snippets once and exports exact content for the selected client',async () => {
  const ui=await monitor();
  ui.onIntegration(()=>Response.json(data));
  await ui.click('connect');
  const body=ui.node('integrationBody');
  assert.ok(!ui.node('dialog').open);
  assert.equal(ui.node('integrationPanel').hidden,false);
  assert.equal(ui.node('connectButton').getAttribute('aria-expanded'),'true');
  assert.match(body.innerHTML,/本机路径/);
  assert.match(body.innerHTML,/&lt;校对&gt;/);
  await ui.poll();
  assert.equal(ui.integrationGets.length,1);
  await ui.click('copy-snippet','prompt'); await ui.click('copy-snippet','config');
  ui.changeClient('codex');
  assert.match(body.innerHTML,/config.toml/);
  assert.match(body.innerHTML,/MCP &amp; 桌面/);
  await ui.click('copy-snippet','config'); await ui.click('download-snippet','config');
  assert.deepEqual(ui.copied,[data.prompt.text,data.configurations[0].text,data.configurations[1].text]);
  assert.equal(ui.downloads[0].filename,'config.toml');
  const downloaded=await fetch(ui.downloads[0].url);
  assert.equal(await downloaded.text(),data.configurations[1].text);
  URL.revokeObjectURL(ui.downloads[0].url);
  await ui.click('close-connect');
  assert.equal(ui.node('integrationPanel').hidden,true);
  assert.equal(ui.node('connectButton').getAttribute('aria-expanded'),'false');
  assert.equal(body.innerHTML,'');
  assert.deepEqual(ui.posts,[]);
});

test('the home panel retries transient errors and marks missing executables',async () => {
  const ui=await monitor();
  ui.onIntegration(()=>Response.json({message:'安装信息读取失败'},{status:503}));
  await ui.click('connect');
  assert.match(ui.node('integrationBody').innerHTML,/安装信息读取失败/);
  assert.match(ui.node('integrationBody').innerHTML,/retry-connect/);
  await ui.poll();
  assert.equal(ui.integrationGets.length,1);
  ui.onIntegration(()=>Response.json({...data,mcpAvailable:false}));
  await ui.click('retry-connect');
  assert.equal(ui.integrationGets.length,2);
  assert.match(ui.node('integrationBody').innerHTML,/未找到 AgentDesk.Mcp.exe/);
  assert.match(ui.node('integrationBody').innerHTML,/本机路径/);
});

test('closing the panel while loading discards stale results without restoring paths or focus',async () => {
  const ui=await monitor();
  let finish;
  ui.onIntegration(()=>new Promise(resolve=>{finish=resolve;}));
  await ui.click('connect');
  await ui.click('close-connect');
  finish(Response.json(data));await turn();
  assert.equal(ui.node('integrationBody').innerHTML,'');
  assert.equal(ui.node('integrationPanel').hidden,true);
  assert.deepEqual(ui.copied,[]);
});
