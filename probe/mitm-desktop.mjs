import {startGateway} from './mitm.mjs'
import {runDesktop} from './desktop-run.mjs'

const [mitm,app,cli,shell,version]=process.argv.slice(2)
let gateway
try {
  gateway=await startGateway(mitm,{lifetime:650})
  const summary=await runDesktop(app,shell,version,600,null,{...gateway,cli})
  console.log(JSON.stringify({...summary,gateway:gateway.stats},null,2))
} catch(e) {
  console.error(/^[a-zA-Z0-9_-]{1,80}$/.test(e.message)?e.message:'desktop-test-error')
  process.exitCode=1
} finally {
  await gateway?.close()
}
