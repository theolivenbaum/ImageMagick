"""Random SVG documents: svg_cases.py SEED COUNT FOLDER. Compare them with: magick FILE a.miff, magick-sharp FILE b.miff."""

import random,sys,os
seed,count,out=int(sys.argv[1]),int(sys.argv[2]),sys.argv[3]
R=random.Random(seed)
cols=["red","#1a2b3c","#fa0","rgb(10,200,30)","rgba(10,20,250,0.5)","none","currentColor","hsl(120,60%,40%)","#000000ff","white","rgb(10%,20%,90%)"]
def n(a,b):
    v=R.uniform(a,b); return R.choice(["%d"%v,"%.1f"%v,"%.3f"%v])
def ln(a,b): return n(a,b)+R.choice(["","","","px","","pt","%"] )
def tr():
    t=[]
    for _ in range(R.randint(1,3)):
        t.append(R.choice([lambda:"translate(%s%s%s)"%(n(-20,30),R.choice([","," ",", "]),n(-20,30)),lambda:"translate(%s)"%n(-9,20),lambda:"rotate(%s)"%n(-90,90),
         lambda:"rotate(%s %s %s)"%(n(-90,90),n(0,60),n(0,60)),lambda:"scale(%s)"%n(.5,2),lambda:"scale(%s,%s)"%(n(.4,2),n(.4,2)),lambda:"skewX(%s)"%n(-30,30),
         lambda:"skewY(%s)"%n(-30,30),lambda:"matrix(%s,%s %s,%s %s %s)"%(n(.5,1.5),n(-.5,.5),n(-.5,.5),n(.5,1.5),n(-9,9),n(-9,9))])())
    return R.choice([" ",", ",""]).join(t)
def paint():
    p={}
    if R.random()<.7:p["fill"]=R.choice(cols+["url(#g1)","url(#g2)","url(#p1)"])
    if R.random()<.6:p["stroke"]=R.choice(cols)
    if R.random()<.4:p["stroke-width"]=n(.5,9)+R.choice(["","","px","pt","%"])
    if R.random()<.2:p["stroke-dasharray"]=R.choice(["5,3","4 2 1","none","7"])
    if R.random()<.1:p["stroke-dashoffset"]=n(0,9)
    if R.random()<.2:p["stroke-linecap"]=R.choice(["butt","round","square"])
    if R.random()<.2:p["stroke-linejoin"]=R.choice(["miter","round","bevel"])
    if R.random()<.1:p["stroke-miterlimit"]=R.choice(["1","4","10"])
    if R.random()<.15:p["opacity"]=n(0,1)
    if R.random()<.15:p["fill-opacity"]=n(0,1)
    if R.random()<.1:p["stroke-opacity"]=R.choice(["0.3","50%"])
    if R.random()<.1:p["fill-rule"]=R.choice(["evenodd","nonzero"])
    if R.random()<.05:p["color"]=R.choice(cols[:5])
    if R.random()<.05:p["shape-rendering"]=R.choice(["crispEdges","auto"])
    a={};s={}
    for k,v in p.items(): (s if R.random()<.4 else a)[k]=v
    r="".join(' %s="%s"'%x for x in a.items())
    if s:r+=' style="%s"'%(R.choice([";","; "]).join("%s:%s"%x for x in s.items())+R.choice(["",";"]))
    if R.random()<.25:r+=' transform="%s"'%tr()
    if R.random()<.1:r+=' class="%s"'%R.choice(["k1","k2","nope"])
    if R.random()<.05:r+=' clip-path="url(#c1)"'
    return r
def pts(k): return R.choice([" ",", "]).join("%s%s%s"%(n(0,100),R.choice([","," "]),n(0,80)) for _ in range(k))
def path():
    s="M%s,%s"%(n(0,90),n(0,70))
    for _ in range(R.randint(1,6)):
        c=R.choice("LlHhVvCcSsQqTtAaZz")
        l=c.islower(); f=lambda:n(-30,30) if l else n(0,95)
        s+=c+{"l":lambda:f()+" "+f(),"h":f,"v":f,"c":lambda:" ".join(f() for _ in range(6)),"s":lambda:",".join(f() for _ in range(4)),"q":lambda:" ".join(f() for _ in range(4)),"t":lambda:f()+" "+f(),
          "a":lambda:"%s %s %s %d %d %s,%s"%(n(5,30),n(5,30),n(0,90),R.randint(0,1),R.randint(0,1),f(),f()),"z":lambda:""}[c.lower()]()
        if c in "zZ" and R.random()<.5:s+="M%s,%s"%(n(0,90),n(0,70))
    return s
def el(d=0):
    k=R.random(); p=paint()
    if k<.15:return '<rect x="%s" y="%s" width="%s" height="%s"%s%s/>'%(ln(0,60),ln(0,60),ln(1,60),ln(1,60),R.choice([""]*3+[' rx="%s"'%n(1,9),' rx="%s" ry="%s"'%(n(1,9),n(1,9))]),p)
    if k<.25:return '<circle cx="%s" cy="%s" r="%s"%s/>'%(ln(0,90),ln(0,70),n(1,40),p)
    if k<.35:return '<ellipse cx="%s" cy="%s" rx="%s" ry="%s"%s/>'%(ln(0,90),ln(0,70),n(1,40),n(1,40),p)
    if k<.42:return '<line x1="%s" y1="%s" x2="%s" y2="%s"%s/>'%(ln(0,90),ln(0,70),ln(0,90),ln(0,70),p)
    if k<.5:return '<%s points="%s"%s/>'%(R.choice(["polygon","polyline"]),pts(R.randint(3,7)),p)
    if k<.7:return '<path d="%s"%s/>'%(path(),p)
    if k<.8:return '<text x="%s" y="%s" font-size="%s"%s%s>%s</text>'%(n(0,60),n(10,75),R.choice(["12","20","small","large","1.5em","14pt"]),R.choice(["",' text-anchor="middle"',' text-anchor="end"',' letter-spacing="1"',' dx="3" dy="2"',' font-weight="bold"',' font-style="italic"',' text-decoration="underline"',' rotate="15"']),p,R.choice(["Hello","a &lt; b","x<tspan%s>span</tspan>y"%paint()," two\n words ","é&#8364;"]))
    if k<.83:return '<use %shref="#%s" x="%s" y="%s"%s/>'%(R.choice(["","xlink:"]),R.choice(["s1","e1","zz"]),n(0,40),n(0,40),p)
    if d<3:return '<g%s>%s</g>'%(p,"\n".join(el(d+1) for _ in range(R.randint(0,3))))
    return '<!-- c -->'
os.makedirs(out,exist_ok=True)
for i in range(count):
    s=""
    if R.random()<.5:s+='<?xml version="1.0"%s?>\n'%R.choice([""," encoding='UTF-8'"])
    s+='<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink"'
    m=R.random()
    if m<.8:s+=' width="%s" height="%s"'%(R.choice(["100","101.5","90px","1in","30mm"]),R.choice(["80","77","60pt"]))
    if m>.5:s+=' viewBox="%s"'%R.choice(["0 0 100 80","10,5,60,50","-10 -10 150 130","0 0 50 70"])
    s+='>\n'
    if R.random()<.8:
        s+='<style>.k1{fill:blue;stroke:red} .k2 { opacity:0.5 ; stroke-width:3px; }</style>\n<defs>\n'
        s+='<linearGradient id="g1" x1="%s" y1="0" x2="%s" y2="%s"%s><stop offset="0" stop-color="red"/><stop offset="%s" stop-color="%s"/><stop offset="1" stop-color="blue"/></linearGradient>\n'%(n(0,20),n(30,100),n(0,60),R.choice([""," gradientUnits=\"userSpaceOnUse\"",' gradientTransform="%s"'%tr()]),R.choice(["0.3","40%",".7"]),R.choice(cols[:5]))
        s+='<radialGradient id="g2" cx="%s" cy="%s" r="%s"><stop offset="0%%" stop-color="yellow"/><stop offset="100%%" style="stop-color:#123"/></radialGradient>\n'%(n(20,60),n(20,60),n(10,60))
        s+='<pattern id="p1" x="0" y="0" width="%s" height="%s"><rect width="5" height="5" fill="green"/></pattern>\n'%(n(6,15),n(6,15))
        s+='<clipPath id="c1"><circle cx="40" cy="40" r="30"/></clipPath><symbol id="s1">%s</symbol><g id="e1">%s</g>\n</defs>\n'%(el(9),el(9))
    s+="\n".join(el() for _ in range(R.randint(1,6)))+"\n</svg>\n"
    open("%s/s%d_%03d.svg"%(out,seed,i),"w").write(s)
