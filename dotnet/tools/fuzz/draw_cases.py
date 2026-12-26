"""Random -draw cases on stdout: draw_cases.py SEED COUNT TOLERANCE. Save as a file in tests/cases to run them."""

import random,sys
R=random.uniform
def num(a,b):
    v=R(a,b); k=random.random()
    return '%d'%v if k<.35 else '%.1f'%v if k<.6 else '%.4f'%v
def pt(): return num(-20,140)+','+num(-20,100)
def path():
    s='M '+pt()
    for _ in range(random.randint(1,6)):
        c=random.choice('LlHhVvCcSsQqTtAaZzMm')
        d=lambda: pt() if c.isupper() else num(-40,40)+' '+num(-40,40)
        k=c.upper()
        if k in 'LTM': s+=' %s %s'%(c,d())
        elif k=='H' or k=='V': s+=' %s%s'%(c,num(0,90) if c.isupper() else num(-40,40))
        elif k=='C': s+=' %s %s %s %s'%(c,d(),d(),d())
        elif k in 'SQ': s+=' %s %s %s'%(c,d(),d())
        elif k=='A': s+=' %s %s %s %s %d %d %s'%(c,num(1,50),num(1,50),num(0,90),random.randint(0,1),random.randint(0,1),d())
        else: s+=' '+c
    return 'path "%s"'%s
def shape():
    k=random.randrange(10)
    if k==0: return 'line %s %s'%(pt(),pt())
    if k==1: return 'rectangle %s %s'%(pt(),pt())
    if k==2:
        x,y=R(-10,80),R(-10,60); return 'roundRectangle %.2f,%.2f %.2f,%.2f %s,%s'%(x,y,x+R(0,80),y+R(0,60),num(0,30),num(0,30))
    if k==3: return 'circle %s %s'%(pt(),pt())
    if k==4: return 'ellipse %s %s,%s %s,%s'%(pt(),num(0,60),num(0,60),num(0,360),num(0,500))
    if k==5: return 'arc %s %s %s,%s'%(pt(),pt(),num(0,360),num(0,400))
    if k==6: return 'polyline '+' '.join(pt() for _ in range(random.randint(2,9)))
    if k==7: return 'polygon '+' '.join(pt() for _ in range(random.randint(3,9)))
    if k==8: return 'bezier '+' '.join(pt() for _ in range(random.randint(3,6)))
    return path()
cols=['red','#0f08','none','white','#123456','rgba(10,200,30,0.3)','gray50','black','url(#p)','url(#g)','url(#r)']
def st():
    o=[]
    for f in ['fill %s'%random.choice(cols),'stroke %s'%random.choice(cols),'stroke-width %s'%num(0,14),'stroke-linejoin '+random.choice(['miter','round','bevel']),
      'stroke-linecap '+random.choice(['butt','round','square']),'fill-rule '+random.choice(['evenodd','nonzero']),'stroke-miterlimit %d'%random.randint(1,12),
      'rotate %s'%num(-40,40),'scale %.2f,%.2f'%(R(.4,2),R(.4,2)),'skewX %s'%num(-20,20),'translate %s'%pt(),
      'opacity %.2f'%R(0,1),'fill-opacity %.2f'%R(0,1),'stroke-opacity %.2f'%R(0,1),
      'stroke-dasharray '+' '.join('%.1f'%R(1,20) for _ in range(random.randint(1,4)))+' stroke-dashoffset %.1f'%R(0,20)]:
        if random.random()<.3: o.append(f)
    if random.random()<.12: o.insert(0,'clip-path url(#c)')
    if random.random()<.08: o.insert(0,'mask url(#m)')
    return ' '.join(o)
random.seed(int(sys.argv[1])); n=int(sys.argv[2]); tol=sys.argv[3]
for i in range(n):
    m=' '.join('push graphic-context %s %s pop graphic-context'%(st(),shape()) for _ in range(random.randint(1,3)))
    pre=''
    if random.random()<.1: pre+='compliance SVG '
    if '#p' in m: pre+='push pattern "p" 0,0 %d,%d %s %s pop pattern '%(R(3,30),R(3,30),'fill red',shape())
    if '#g' in m: pre+='push gradient "g" linear %s %s stop-color red 0 stop-color #00f8 %.2f stop-color none 1 pop gradient '%(pt(),pt(),R(0,1))
    if '#r' in m: pre+='push gradient "r" radial %s %s %s stop-color white 0 stop-color blue 1 pop gradient '%(pt(),pt(),num(1,30))
    if '#c' in m: pre+='push clip-path "c" %s pop clip-path '%shape()
    if '#m' in m: pre+='push mask "m" fill white %s pop mask '%shape()
    aa='+antialias ' if random.random()<.08 else ''
    print("op | fuzz%d | photo:%s:%s | %s-draw '%s' | tol=%s"%(i,random.choice(['123x77','64x65','33x17']),random.choice(['rgb','rgba','gray','graya']),aa,pre+m,tol))
