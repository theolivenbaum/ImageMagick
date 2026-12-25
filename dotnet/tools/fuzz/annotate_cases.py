"""Random -annotate cases on stdout: annotate_cases.py SEED COUNT FONT_FILE... Save as a file in tests/cases to run them."""
import random,sys,glob
random.seed(int(sys.argv[1])); fonts=sys.argv[3:]
R=random.uniform
W=['Hello','WAVE To','fijord','ÄÖü é','(x+y)*2','@#&%%','"quote"','quick brown','jumps','Lazy dog.','0123456789','a  b','Ткань','λόγος','\\n','T.','x\\ny z']
for i in range(int(sys.argv[2])):
    t=' '.join(random.choice(W) for _ in range(random.randint(1,4)))
    o="-font %s -pointsize %s "%(random.choice(fonts),random.choice(['%d'%R(6,60),'%.1f'%R(6,40),'%.2f'%R(10,90)]))
    if random.random()<.3:o+="-fill '%s' "%random.choice(['red','#0f08','none','gray50'])
    if random.random()<.2:o+="-stroke '%s' -strokewidth %.1f "%(random.choice(['blue','#0f08']),R(.3,5))
    if random.random()<.2:o+="-undercolor '%s' "%random.choice(['blue','#0f08'])
    if random.random()<.2:o+="-kerning %.1f "%R(-3,5)
    if random.random()<.2:o+="-interword-spacing %.1f "%R(-3,15)
    if random.random()<.2:o+="-interline-spacing %.1f "%R(-3,15)
    if random.random()<.15:o+="-density %d "%R(40,150)
    if random.random()<.5:o+="-gravity %s "%random.choice('NorthWest North NorthEast West Center East SouthWest South SouthEast'.split())
    g=random.choice(['','%dx%d'%((R(-90,90),)*2),'0x%d'%R(-40,40),'%dx%d'%(R(0,360),R(0,360))])
    print("op | t%d | photo:%s:%s | %s-annotate %s+%d+%d '%s' | tol=0.1"%(i,random.choice(['223x77','164x165','33x17']),random.choice(['rgb','rgba','gray','graya']),o,g,R(0,60),R(0,60),t))
