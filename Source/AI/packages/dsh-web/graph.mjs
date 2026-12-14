// DeepSeek Harness client/modules — MIT, see LICENSE. Browser boot ordering only.
const CLIENT_MODULES_ID = "@deepseek-ai/dsh-client-modules";
const stripClientSuffix = (spec) => spec.endsWith("/client") ? spec.slice(0, -7) : spec;
function orderByModuleGraph(entries) {
  const rowsById = /* @__PURE__ */ new Map();
  for (const entry of entries) rowsById.set(entry.id, entry);
  const ordered = [];
  const placed = /* @__PURE__ */ new Set();
  const open = [];
  const visit = (entry) => {
    if (placed.has(entry.id)) return;
    const cycleStart = open.indexOf(entry.id);
    if (cycleStart !== -1) {
      throw new Error(
        `client-modules: module graph cycle ${[...open.slice(cycleStart), entry.id].join(" -> ")} \u2014 a requested package row must precede its consumers, and factory-form CJS cannot deliver partial exports`
      );
    }
    open.push(entry.id);
    for (const name of entry.external ?? []) {
      const dependency = rowsById.get(name) ?? rowsById.get(stripClientSuffix(name));
      if (dependency === entry) {
        throw new Error(
          `client-modules: "${entry.id}" requests module "${name}" that it answers itself \u2014 a row must not declare its own package in dsh.client.external`
        );
      }
      if (dependency !== void 0) visit(dependency);
    }
    open.pop();
    placed.add(entry.id);
    ordered.push(entry);
  };
  for (const entry of entries) visit(entry);
  return ordered;
}
function bootInjections(graph) {
  const bootstrapId = JSON.stringify(CLIENT_MODULES_ID);
  const queue = `(()=>{
const pendingQueue=[]
window.__ModuleLoader__={
  mode:"queue",
  pendingQueue,
  load(registration){pendingQueue.push(registration)},
  create(options){
    if(this.mode!=="queue")throw new Error("client-modules: window.__ModuleLoader__.create called after module-system boot")
    const index=pendingQueue.findIndex(registration=>registration.id===${bootstrapId})
    const registration=pendingQueue[index]
    if(registration===undefined)throw new Error("client-modules: HTML did not preload ${CLIENT_MODULES_ID}/client.js")
    pendingQueue.splice(index,1)
    const exports=registration.factory(specifier=>{
      throw new Error('client-modules: ${CLIENT_MODULES_ID}/client.js requested external "'+specifier+'" before the module system existed')
    })
    if(typeof exports!=="object"||exports===null||typeof exports.createClientModuleSystem!=="function"||typeof exports.apply!=="function"){
      throw new Error("client-modules: ${CLIENT_MODULES_ID}/client.js did not export the bootstrap module face")
    }
    return exports.createClientModuleSystem(this,{id:registration.id,exports},options)
  }
}
})()`;
  const bootstrap = graph.batches.filter((batch) => batch.phase === "bootstrap");
  const application = graph.batches.filter((batch) => batch.phase === "application");
  const rows = [{ kind: "script", placement: "head", text: queue }];
  for (const batch of application) {
    rows.push({ kind: "script-preload", src: batch.url });
  }
  for (const batch of bootstrap) {
    rows.push({ kind: "script-src", placement: "head", src: batch.url });
  }
  rows.push({ kind: "global", name: "__DSH_BOOT__", value: graph });
  return rows;
}
export {
  bootInjections,
  orderByModuleGraph
};
