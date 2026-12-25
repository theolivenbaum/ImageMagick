/* mktiff DIR: many small TIFF files, one for each combination that libtiff can write. */
#include <tiffio.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>
#define W 37
#define H 29
static const char *dir;
static double val(int x,int y,int c){double v=0.5+0.45*sin(x*0.31+c)*cos(y*0.23+2*c);if(((x/5+y/7)&3)==0)v=v*0.3+c*0.05;return v;}
static void make1(const char *name,const char *mode,int comp,int photo,int bits,int fmt,int spp,int planar,int tw,int th,int rps,int (*extra)(TIFF*))
{
  char path[600]; snprintf(path,600,"%s/%s.tif",dir,name);
  TIFF *t=TIFFOpen(path,mode); if(!t)return;
  TIFFSetField(t,TIFFTAG_IMAGEWIDTH,W);TIFFSetField(t,TIFFTAG_IMAGELENGTH,H);
  TIFFSetField(t,TIFFTAG_BITSPERSAMPLE,bits);TIFFSetField(t,TIFFTAG_SAMPLESPERPIXEL,spp);
  TIFFSetField(t,TIFFTAG_SAMPLEFORMAT,fmt);
  if(!TIFFSetField(t,TIFFTAG_COMPRESSION,comp)){TIFFClose(t);remove(path);printf("no %s\n",name);return;}
  TIFFSetField(t,TIFFTAG_PHOTOMETRIC,photo);TIFFSetField(t,TIFFTAG_PLANARCONFIG,planar);
  if(tw){TIFFSetField(t,TIFFTAG_TILEWIDTH,tw);TIFFSetField(t,TIFFTAG_TILELENGTH,th);}
  else if(rps)TIFFSetField(t,TIFFTAG_ROWSPERSTRIP,rps);
  if(photo==PHOTOMETRIC_PALETTE){static uint16_t r[65536],g[65536],b[65536];int n=1<<bits;for(int i=0;i<n;i++){r[i]=i*65535/(n-1);g[i]=65535-r[i];b[i]=(i*7919)&65535;}TIFFSetField(t,TIFFTAG_COLORMAP,r,g,b);}
  { int base=photo==PHOTOMETRIC_MINISBLACK||photo==PHOTOMETRIC_MINISWHITE||photo==PHOTOMETRIC_PALETTE||photo==PHOTOMETRIC_LOGL?1:photo==PHOTOMETRIC_SEPARATED?4:3;
    if(spp>base){uint16_t e[8]={EXTRASAMPLE_UNASSALPHA,0,0,0,0,0,0,0};TIFFSetField(t,TIFFTAG_EXTRASAMPLES,spp-base,e);} }
  if(extra&&!extra(t)){TIFFClose(t);remove(path);printf("no %s\n",name);return;}
  int cw=tw?tw:W, ch=tw?th:(rps?rps:H), planes=planar==2?spp:1, per=planar==2?1:spp;
  tmsize_t size=tw?TIFFTileSize(t):TIFFStripSize(t); int row=tw?TIFFTileRowSize(t):TIFFScanlineSize(t);
  unsigned char *buf=calloc(1,size+4096); int ok=1;
  for(int p=0;p<planes;p++)for(int y0=0;y0<H;y0+=ch)for(int x0=0;x0<W;x0+=cw){
    memset(buf,0,size);
    int rows=tw?th:(y0+ch>H?H-y0:ch);
    for(int y=0;y<rows;y++){unsigned char *q=buf+(tmsize_t)y*row;unsigned long acc=0;int have=0;
      for(int x=0;x<cw;x++)for(int s=0;s<per;s++){int X=x0+x>W-1?W-1:x0+x,Y=y0+y>H-1?H-1:y0+y;double v=val(X,Y,planar==2?p:s);
        if(fmt==SAMPLEFORMAT_IEEEFP){ if(bits==32){float f=v;if(photo==PHOTOMETRIC_LOGL||photo==PHOTOMETRIC_LOGLUV)f=v*3;memcpy(q,&f,4);q+=4;}else if(bits==64){memcpy(q,&v,8);q+=8;}else{unsigned short h=0x3000+(int)(v*2048);memcpy(q,&h,2);q+=2;} }
        else if(photo==PHOTOMETRIC_LOGL&&bits==16){short h=(short)(20000*(v-0.3));memcpy(q,&h,2);q+=2;}
        else if(photo==PHOTOMETRIC_LOGLUV&&bits==16){short h=per==1?0:(s==0?(short)(16000+v*2000):(short)((s==1?0.21:0.47)*32768+v*2000));memcpy(q,&h,2);q+=2;}
        else if(photo==PHOTOMETRIC_LOGLUV&&bits==32){unsigned u=((unsigned)(16000+v*2000)<<16)|((unsigned)(80+v*20)<<8)|(unsigned)(190+v*10);memcpy(q,&u,4);q+=4;}
        else if(bits==8){*q++=fmt==2?(unsigned char)(signed char)(v*255-128):(unsigned char)(v*255);}
        else if(bits==16){unsigned short h=fmt==2?(unsigned short)(short)(v*65535-32768):(unsigned short)(v*65535);memcpy(q,&h,2);q+=2;}
        else if(bits==32){unsigned h=fmt==2?(unsigned)(int)(v*4294967295.0-2147483648.0):(unsigned)(v*4294967295.0);memcpy(q,&h,4);q+=4;}
        else {unsigned long m=(1ul<<bits)-1;acc=acc<<bits|(unsigned long)(v*m+0.5);have+=bits;while(have>=8){have-=8;*q++=(unsigned char)(acc>>have);}}
      }
      if(have)*q=(unsigned char)(acc<<(8-have));
    }
    tmsize_t n=tw?TIFFWriteEncodedTile(t,TIFFComputeTile(t,x0,y0,0,p),buf,size):TIFFWriteEncodedStrip(t,TIFFComputeStrip(t,y0,p),buf,(tmsize_t)rows*row);
    if(n<0)ok=0;
  }
  free(buf); TIFFClose(t); if(!ok){remove(path);printf("no %s\n",name);} 
}
#include <unistd.h>
#include <sys/wait.h>
static void make(const char *name,const char *mode,int comp,int photo,int bits,int fmt,int spp,int planar,int tw,int th,int rps,int (*extra)(TIFF*))
{fflush(stdout);int p=fork(),st;if(!p){freopen("/dev/null","w",stderr);make1(name,mode,comp,photo,bits,fmt,spp,planar,tw,th,rps,extra);fflush(stdout);_exit(0);}waitpid(p,&st,0);if(st){char q[600];snprintf(q,600,"%s/%s.tif",dir,name);remove(q);printf("crash %s\n",name);}}
static double maxz; static int lercadd; static int pred;
static int lerc(TIFF*t){return TIFFSetField(t,TIFFTAG_LERC_ADD_COMPRESSION,lercadd)&&TIFFSetField(t,TIFFTAG_LERC_MAXZERROR,maxz);}
static int predictor(TIFF*t){return TIFFSetField(t,TIFFTAG_PREDICTOR,pred);}
static int pixarfmt; static int pixar(TIFF*t){return TIFFSetField(t,TIFFTAG_PIXARLOGDATAFMT,pixarfmt);}
static int logfmt; static int sgilog(TIFF*t){return TIFFSetField(t,TIFFTAG_SGILOGDATAFMT,logfmt);}
static int lsb(TIFF*t){return TIFFSetField(t,TIFFTAG_FILLORDER,FILLORDER_LSB2MSB);}
static void quiet(const char*m,const char*f,va_list a){(void)m;(void)f;(void)a;}
static void all(const char*base,int comp,int photo,int bits,int fmt,int spp,int(*x)(TIFF*)){
  char n[200];const char*e[]={"wl","wb"};
  for(int b=0;b<2;b++){
   snprintf(n,200,"%s-s-%s",base,b?"be":"le");make(n,e[b],comp,photo,bits,fmt,spp,1,0,0,8,x);
   snprintf(n,200,"%s-t-%s",base,b?"be":"le");make(n,e[b],comp,photo,bits,fmt,spp,1,16,16,0,x);
   if(spp>1){snprintf(n,200,"%s-ps-%s",base,b?"be":"le");make(n,e[b],comp,photo,bits,fmt,spp,2,0,0,8,x);
   snprintf(n,200,"%s-pt-%s",base,b?"be":"le");make(n,e[b],comp,photo,bits,fmt,spp,2,16,16,0,x);}
  }
}
int main(int c,char**v){
  dir=v[1];TIFFSetWarningHandler(quiet);TIFFSetErrorHandler(quiet);char n[200];
  struct{int bits,fmt;}k[]={{8,1},{8,2},{16,1},{16,2},{32,1},{32,2},{32,3},{64,3}};
  for(int i=0;i<8;i++)for(int z=0;z<3;z++)for(lercadd=0;lercadd<3;lercadd++){maxz=z==0?0:z==1?(k[i].fmt==3?0.001:1):(k[i].fmt==3?0.02:k[i].bits==8?5:k[i].bits==16?300:1e7);
    snprintf(n,200,"lerc%d-%d%c-e%d-gray",lercadd,k[i].bits," uif"[k[i].fmt],z);all(n,34887,1,k[i].bits,k[i].fmt,1,lerc);
    snprintf(n,200,"lerc%d-%d%c-e%d-rgb",lercadd,k[i].bits," uif"[k[i].fmt],z);all(n,34887,2,k[i].bits,k[i].fmt,3,lerc);
    snprintf(n,200,"lerc%d-%d%c-e%d-rgba",lercadd,k[i].bits," uif"[k[i].fmt],z);all(n,34887,2,k[i].bits,k[i].fmt,4,lerc);
  }
  logfmt=0;all("logl-f",34676,PHOTOMETRIC_LOGL,32,3,1,sgilog);
  logfmt=1;all("logl-16",34676,PHOTOMETRIC_LOGL,16,2,1,sgilog);
  logfmt=0;all("logluv-f",34676,PHOTOMETRIC_LOGLUV,32,3,3,sgilog);logfmt=1;all("logluv-16",34676,PHOTOMETRIC_LOGLUV,16,2,3,sgilog);
  logfmt=2;all("logluv-raw",34676,PHOTOMETRIC_LOGLUV,32,1,1,sgilog);
  logfmt=0;all("logluv24-f",34677,PHOTOMETRIC_LOGLUV,32,3,3,sgilog);logfmt=1;all("logluv24-16",34677,PHOTOMETRIC_LOGLUV,16,2,3,sgilog);
  logfmt=2;all("logluv24-raw",34677,PHOTOMETRIC_LOGLUV,32,1,1,sgilog);
  { int f[]={0,1,2,3,4,5};int b[]={8,8,16,16,16,32};int q[]={1,1,1,1,1,3};for(int i=0;i<6;i++)for(int s=1;s<=4;s++){if(s==2)continue;pixarfmt=f[i];snprintf(n,200,"pixar%d-%d",i,s);all(n,32909,s==1?1:2,b[i],q[i],s,pixar);} }
  int comps[]={1,5,8,32773,34925,50000};const char*cn[]={"none","lzw","zip","pack","lzma","zstd"};
  for(int i=0;i<6;i++){
    int B[]={1,2,3,4,6,8,10,12,14,16,24,32};
    for(int j=0;j<12;j++){ int P[]={0,1,3,2,5,6,8,4,9,10,32803,34892};int S[]={1,1,1,3,4,3,3,1,3,3,1,3};
      for(int m=0;m<12;m++){ if(P[m]==3&&B[j]>16)continue; if(i&&(m>5||B[j]>16||(B[j]&(B[j]-1))))continue; snprintf(n,200,"%s-%d-%d",cn[i],P[m],B[j]);all(n,comps[i],P[m],B[j],1,S[m],0);
       if(P[m]!=4&&P[m]<32000&&i<2){snprintf(n,200,"%s-%d-%da",cn[i],P[m],B[j]);all(n,comps[i],P[m],B[j],1,S[m]+1,0);}
       if(!i&&P[m]<3){snprintf(n,200,"%s-%d-%dlsb",cn[i],P[m],B[j]);all(n,comps[i],P[m],B[j],1,S[m],lsb);if(B[j]==8||B[j]==16||B[j]==32){snprintf(n,200,"%s-%d-%dsx",cn[i],P[m],B[j]);all(n,comps[i],P[m],B[j],2,S[m],0);}}
      }}
    int F[]={16,32,64};for(int j=0;j<3;j++)for(int s=1;s<=4;s++){if(s==2)continue;snprintf(n,200,"%s-f%d-%d",cn[i],F[j],s);all(n,comps[i],s==1?1:2,F[j],3,s,0);
      if(i&&i!=3){pred=3;snprintf(n,200,"%s-f%d-%d-p3",cn[i],F[j],s);all(n,comps[i],s==1?1:2,F[j],3,s,predictor);pred=2;snprintf(n,200,"%s-f%d-%d-p2",cn[i],F[j],s);all(n,comps[i],s==1?1:2,F[j],3,s,predictor);}}
  }
  int fx[]={2,32771,3,4,34661};for(int i=0;i<5;i++){snprintf(n,200,"bw%d",fx[i]);all(n,fx[i],0,1,1,1,0);snprintf(n,200,"bw%d-k",fx[i]);all(n,fx[i],1,1,1,1,0);snprintf(n,200,"bw%d-lsb",fx[i]);all(n,fx[i],0,1,1,1,lsb);}
  int jp[]={7,50001};for(int i=0;i<2;i++){all(i?"webp-rgb":"jpeg-rgb",jp[i],2,8,1,3,0);all(i?"webp-rgba":"jpeg-rgba",jp[i],2,8,1,4,0);all(i?"webp-gray":"jpeg-gray",jp[i],1,8,1,1,0);all(i?"webp-cmyk":"jpeg-cmyk",jp[i],5,8,1,4,0);all(i?"webp-lab":"jpeg-lab",jp[i],8,8,1,3,0);}
  return 0;}
