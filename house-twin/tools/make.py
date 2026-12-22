# Step 4: assemble the viewer page out/mallingsrudveien-30.html from web/ + build/, with three.js inlined so the page is one file.
import os; os.makedirs("out",exist_ok=True)   # out/ is not in git
rd=lambda p:open(p,encoding='utf-8').read()
def swap(s,a,b):
    assert s.count(a)==1,f'{a!r} occurs {s.count(a)} times'
    return s.replace(a,b)
s=rd('web/head.part')+rd('web/body.part')
s=swap(s,'<link rel="preload" as="script" href="three.min.js">\n','')
s=swap(s,'<script src="three.min.js"></script>','<script>'+rd('vendor/three.min.js').replace('</script','<\\/script')+'</script>')
s=swap(swap(s,'__MODEL__',rd('build/model.json')),'__PLANS__',rd('build/plans.json'))
open('out/mallingsrudveien-30.html','w',encoding='utf-8',newline='\n').write(s)
print('wrote out/mallingsrudveien-30.html',len(s)//1024,'KB')
