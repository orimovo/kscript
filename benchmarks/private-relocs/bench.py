import subprocess, random, time, statistics, json, os, resource
work = {'hello':'hello','fib':'832040','strings':'200000 1180000 true','lists':'1000000 749998500000 999999','maps':'50000 5000000','sieve':'148933','loop':'19999999','files':'19999900000','json':'6640741 100000 14999850000'}
modes=['control','table','populated']; rng=random.Random(50139); rows=[]
for n in range(-4,101):
 for name in rng.sample(list(work),len(work)):
  if n>=15 and name!='hello': continue
  vals={}
  variants = modes + ['php'] if name == 'hello' else modes
  for mode in rng.sample(variants,len(variants)):
   start=resource.getrusage(resource.RUSAGE_CHILDREN)
   a=time.perf_counter_ns()
   command=['php','-n','-d','memory_limit=512M','benchmarks/php/hello.php'] if mode=='php' else ['/tmp/out/'+mode+'/KScriptLean','benchmarks/kscript/'+name+'.kscript']
   p=subprocess.run(command,capture_output=True,timeout=30)
   vals[mode]=(time.perf_counter_ns()-a)/1e6
   end=resource.getrusage(resource.RUSAGE_CHILDREN)
   vals[mode+'_faults']=end.ru_minflt-start.ru_minflt
   vals[mode+'_user_ms']=(end.ru_utime-start.ru_utime)*1000
   vals[mode+'_sys_ms']=(end.ru_stime-start.ru_stime)*1000
   assert (p.returncode,p.stdout,p.stderr)==(0,(work[name]+'\n').encode(),b''),(name,p)
  if n>=0: rows.append(dict(n=n,name=name,**vals))
open(os.path.join(os.environ['KS_RESULTS'],'samples.json'),'w').write(json.dumps(rows))
for name in work:
 subset=[r for r in rows if r['name']==name]
 for mode in (modes[1:]+['php'] if name=='hello' else modes[1:]):
  d=[r[mode]-r['control'] for r in subset]
  ci=sorted(statistics.median(rng.choices(d,k=len(d))) for i in range(3000))
  print(name,mode,round(statistics.median(r['control'] for r in subset),3),round(statistics.median(r[mode] for r in subset),3),round(statistics.median(d),3),[round(ci[i],3) for i in (74,2924)],flush=True)
print('hello median minor faults, user CPU ms, system CPU ms')
for mode in modes+['php']:
 print(mode,*[statistics.median(r[mode+'_'+key] for r in rows if r['name']=='hello') for key in ['faults','user_ms','sys_ms']])
