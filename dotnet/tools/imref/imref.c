/*
  imref: reference oracle. Drives the original ImageMagick (built from this repository) for the MagickSharp harness.

  Reads one tab-separated command per line on stdin; answers one line on stdout: "ok ..." or "err ...".
  Images are exchanged as MSF (exact float quanta, see WriteMsf); "a.msf+b.msf" is an image list.

    run        <in> <out.msf> <tokens...>          apply `magick` CLI options
    bench      <in> <min-ms> <tokens...>           time them; ok <median-ms> <min-ms> <iterations>
    write      <in> <path> <tokens...>             apply settings, then encode to path (FORMAT:path allowed)
    read       <path> <out.msf>                    decode any file
    benchread  <path> <min-ms>                     time decoding from memory
    benchwrite <in> <FORMAT> <min-ms> <tokens...>  time encoding to memory; the output adds the encoded byte count
    threads    <n>
    version

  Each CLI token is its own tab-separated field.
*/
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <MagickWand/MagickWand.h>
#include "MagickWand/studio.h"
#include "MagickWand/magick-wand-private.h"
#include "MagickWand/wandcli-private.h"
#include "MagickWand/operation.h"

#define MaxTokens 512
#define MaxSamples 100000

static double Now(void)
{
  struct timespec t;
  clock_gettime(CLOCK_MONOTONIC,&t);
  return t.tv_sec*1000.0+t.tv_nsec/1.0e6;
}

static int CompareDouble(const void *a,const void *b)
{
  double x=*(const double *) a,y=*(const double *) b;
  return x < y ? -1 : x > y ? 1 : 0;
}

/* Reports and clears an exception; returns non-zero if it was an error. */
static int Failed(ExceptionInfo *e)
{
  if (e->severity >= ErrorException)
    {
      printf("err %s %s\n",e->reason ? e->reason : "?",e->description ? e->description : "");
      ClearMagickException(e);
      return 1;
    }
  ClearMagickException(e);
  return 0;
}

/* MSF frame: "MSF1 width height colorspace alpha pagew pageh pagex pagey[ meta]\n" then native floats, interleaved
   Gray|RGB [K] [A] [meta channels]. Frames are concatenated. */
static int WriteMsf(Image *images,const char *path,ExceptionInfo *e)
{
  FILE *f=fopen(path,"wb");
  if (f == NULL) { printf("err cannot open %s\n",path); return 0; }
  for (Image *image=GetFirstImageInList(images); image != NULL; image=GetNextImageInList(image))
  {
    int gray=image->number_channels < 3 || GetPixelGreenTraits(image) == UndefinedPixelTrait ||
      GetPixelChannelOffset(image,GreenPixelChannel) == GetPixelChannelOffset(image,RedPixelChannel);
    int alpha=image->alpha_trait != UndefinedPixelTrait, cmyk=image->colorspace == CMYKColorspace;
    int meta=(int) image->number_meta_channels, n=(gray ? 1 : 3)+cmyk+alpha+meta;
    char count[16]="";
    if (meta > 0) snprintf(count,sizeof(count)," %d",meta);
    fprintf(f,"MSF1 %zu %zu %s %d %zu %zu %zd %zd%s\n",image->columns,image->rows,
      CommandOptionToMnemonic(MagickColorspaceOptions,image->colorspace),alpha,
      image->page.width,image->page.height,image->page.x,image->page.y,count);
    float *row=malloc(image->columns*n*sizeof(float));
    for (ssize_t y=0; y < (ssize_t) image->rows; y++)
    {
      const Quantum *p=GetVirtualPixels(image,0,y,image->columns,1,e);
      if (p == NULL) { free(row); fclose(f); Failed(e); return 0; }
      float *q=row;
      for (size_t x=0; x < image->columns; x++, p+=GetPixelChannels(image))
      {
        *q++=GetPixelRed(image,p);
        if (!gray) { *q++=GetPixelGreen(image,p); *q++=GetPixelBlue(image,p); }
        if (cmyk) *q++=GetPixelBlack(image,p);
        if (alpha) *q++=GetPixelAlpha(image,p);
        for (int i=0; i < meta; i++) *q++=p[GetPixelChannelOffset(image,(PixelChannel) (MetaPixelChannels+i))];
      }
      fwrite(row,sizeof(float),image->columns*n,f);
    }
    free(row);
  }
  fclose(f);
  return 1;
}

static Image *ReadMsf(const ImageInfo *info,const char *path,ExceptionInfo *e)
{
  Image *list=NewImageList();
  FILE *f=fopen(path,"rb");
  char line[512],space[64];
  size_t w,h,pw,ph;
  ssize_t px,py;
  int alpha,meta;
  if (f == NULL) return NULL;
  while (fgets(line,sizeof(line),f) != NULL && (meta=0,
    sscanf(line,"MSF1 %zu %zu %63s %d %zu %zu %zd %zd %d",&w,&h,space,&alpha,&pw,&ph,&px,&py,&meta)) >= 8)
  {
    Image *image=AcquireImage(info,e);
    ColorspaceType c=(ColorspaceType) ParseCommandOption(MagickColorspaceOptions,MagickFalse,space);
    SetImageExtent(image,w,h,e);
    SetImageColorspace(image,c,e);
    if (alpha) SetImageAlphaChannel(image,OnAlphaChannel,e);
    if (meta > 0) SetPixelMetaChannels(image,(size_t) meta,e);
    int gray=c == GRAYColorspace || c == LinearGRAYColorspace, cmyk=c == CMYKColorspace;
    int n=(gray ? 1 : 3)+cmyk+alpha+meta;
    float *row=malloc(w*n*sizeof(float));
    for (size_t y=0; y < h; y++)
    {
      Quantum *q=QueueAuthenticPixels(image,0,(ssize_t) y,w,1,e);
      if (q == NULL || fread(row,sizeof(float),w*n,f) != w*n) break;
      const float *p=row;
      for (size_t x=0; x < w; x++, q+=GetPixelChannels(image))
      {
        SetPixelRed(image,*p++,q);
        if (!gray) { SetPixelGreen(image,*p++,q); SetPixelBlue(image,*p++,q); }
        if (cmyk) SetPixelBlack(image,*p++,q);
        if (alpha) SetPixelAlpha(image,*p++,q);
        for (int i=0; i < meta; i++) q[GetPixelChannelOffset(image,(PixelChannel) (MetaPixelChannels+i))]=*p++;
      }
      SyncAuthenticPixels(image,e);
    }
    free(row);
    image->page.width=pw; image->page.height=ph; image->page.x=px; image->page.y=py;
    AppendImageToList(&list,image);
  }
  fclose(f);
  return GetFirstImageInList(list);
}

/* Loaded inputs are cached so repeated cases on the same image stay cheap. */
static struct { char *key; Image *images; } cache[16];
static int cache_next;

/* A clone shares its pixel cache, which also holds the virtual-pixel method: without this reset, -virtual-pixel in one
   command would leak into later commands on the same input. */
static Image *CloneInput(Image *cached,ExceptionInfo *e)
{
  Image *images=CloneImageList(cached,e);
  for (Image *image=images; image != NULL; image=GetNextImageInList(image))
    (void) SetImageVirtualPixelMethod(image,UndefinedVirtualPixelMethod,e);
  return images;
}

static Image *LoadInput(const char *spec,ExceptionInfo *e)
{
  for (int i=0; i < 16; i++)
    if (cache[i].key != NULL && strcmp(cache[i].key,spec) == 0) return CloneInput(cache[i].images,e);
  ImageInfo *info=AcquireImageInfo();
  Image *list=NewImageList();
  char *copy=strdup(spec),*save=NULL;
  for (char *p=strtok_r(copy,"+",&save); p != NULL; p=strtok_r(NULL,"+",&save))
  {
    size_t n=strlen(p);
    Image *image;
    if (n > 4 && strcmp(p+n-4,".msf") == 0) image=ReadMsf(info,p,e);
    else { CopyMagickString(info->filename,p,MagickPathExtent); image=ReadImage(info,e); }
    if (image == NULL)
      {
        if (!Failed(e)) printf("err cannot read %s\n",p);
        if (list != NULL) DestroyImageList(list);
        free(copy); DestroyImageInfo(info);
        return NULL;
      }
    AppendImageToList(&list,image);
  }
  free(copy);
  DestroyImageInfo(info);
  list=GetFirstImageInList(list);
  int slot=cache_next++ % 16;
  if (cache[slot].key != NULL) { free(cache[slot].key); DestroyImageList(cache[slot].images); }
  cache[slot].key=strdup(spec);
  cache[slot].images=list;
  return CloneInput(list,e);
}

/* Applies CLI tokens exactly like the `magick` command does; consumes images, returns a CLI wand holding the result. */
static MagickCLI *Apply(Image *images,int argc,char **argv,ExceptionInfo *e)
{
  MagickCLI *cli=AcquireMagickCLI(NULL,e);
  cli->process_flags=MagickScriptArgsFlags;
  cli->wand.images=images;
  if (argc > 0) ProcessCommandOptions(cli,argc,argv,0);
  /* "( ... )" and pending settings are synchronised the same way -write does it. */
  if (cli->wand.images != NULL) SyncImagesSettings(cli->wand.image_info,cli->wand.images,e);
  return cli;
}

static void Finish(MagickCLI *cli)
{
  (void) DestroyMagickCLI(cli);
  /* Mask pictures and -set registry: values must not reach the next command. */
  for ( ; ; )
  {
    ResetImageRegistryIterator();
    const char *key=(const char *) GetNextImageRegistry();
    if (key == NULL || DeleteImageRegistry(key) == MagickFalse) break;
  }
}

static void Report(double *samples,int n,const char *extra)
{
  qsort(samples,n,sizeof(double),CompareDouble);
  printf("ok %.6f %.6f %d%s\n",samples[n/2],samples[0],n,extra);
}

int main(void)
{
  static double samples[MaxSamples];
  char *line=NULL;
  size_t cap=0;
  MagickWandGenesis();
  setvbuf(stdout,NULL,_IOLBF,0);
  while (getline(&line,&cap,stdin) > 0)
  {
    char *t[MaxTokens];
    int n=0;
    line[strcspn(line,"\r\n")]=0;
    for (char *p=line; p != NULL && n < MaxTokens-1; ) t[n++]=strsep(&p,"\t");
    t[n]=NULL;
    /* DestroyMagickCLI also destroys the exception it was given, so each command uses a fresh one. */
    ExceptionInfo *e=AcquireExceptionInfo();
    if (strcmp(t[0],"version") == 0) printf("ok %s\n",GetMagickVersion(NULL));
    else if (strcmp(t[0],"threads") == 0 && n == 2)
      {
        SetMagickResourceLimit(ThreadResource,(MagickSizeType) atoi(t[1]));
        printf("ok %d\n",(int) GetMagickResourceLimit(ThreadResource));
      }
    else if (strcmp(t[0],"run") == 0 && n >= 3)
      {
        Image *in=LoadInput(t[1],e);
        if (in != NULL)
          {
            MagickCLI *cli=Apply(in,n-3,t+3,e);
            int bad=Failed(cli->wand.exception);
            if (!bad && cli->wand.images == NULL) printf("err no images left\n");
            else if (!bad && WriteMsf(cli->wand.images,t[2],e)) printf("ok\n");
            Finish(cli);
            continue;
          }
      }
    else if (strcmp(t[0],"read") == 0 && n == 3)
      {
        ImageInfo *info=AcquireImageInfo();
        CopyMagickString(info->filename,t[1],MagickPathExtent);
        Image *image=ReadImage(info,e);
        if (image == NULL) { if (!Failed(e)) printf("err cannot read %s\n",t[1]); }
        else { if (WriteMsf(image,t[2],e)) printf("ok\n"); DestroyImageList(image); }
        DestroyImageInfo(info);
      }
    else if (strcmp(t[0],"write") == 0 && n >= 3)
      {
        Image *in=LoadInput(t[1],e);
        if (in != NULL)
          {
            MagickCLI *cli=Apply(in,n-3,t+3,e);
            ImageInfo *info=CloneImageInfo(cli->wand.image_info);
            CopyMagickString(info->filename,t[2],MagickPathExtent);
            if (!Failed(cli->wand.exception))
              {
                WriteImages(info,cli->wand.images,t[2],cli->wand.exception);
                if (!Failed(cli->wand.exception)) printf("ok\n");
              }
            DestroyImageInfo(info);
            Finish(cli);
            continue;
          }
      }
    else if (strcmp(t[0],"bench") == 0 && n >= 3)
      {
        Image *in=LoadInput(t[1],e);
        if (in != NULL)
          {
            double budget=atof(t[2]),total=0;
            int count=0,bad=0;
            for (int i=0; !bad && count < MaxSamples && (total < budget || count < 3); i++)
            {
              Image *images=CloneImageList(in,e);
              ExceptionInfo *ce=AcquireExceptionInfo();
              double start=Now();
              MagickCLI *cli=Apply(images,n-3,t+3,ce);
              double elapsed=Now()-start;
              bad=Failed(cli->wand.exception);
              Finish(cli);
              if (i == 0) continue;  /* first call warms caches and thread pool */
              samples[count++]=elapsed; total+=elapsed;
            }
            if (!bad) Report(samples,count,"");
            DestroyImageList(in);
          }
      }
    else if (strcmp(t[0],"benchread") == 0 && (n == 3 || n == 4))
      {
        size_t length;
        void *blob=FileToBlob(t[1],~0UL,&length,e);
        double budget=atof(t[2]),total=0;
        int count=0,bad=blob == NULL;
        if (bad && !Failed(e)) printf("err cannot read %s\n",t[1]);
        for (int i=0; !bad && count < MaxSamples && (total < budget || count < 3); i++)
        {
          ImageInfo *info=AcquireImageInfo();
          /* An optional format, for files without a magic number. */
          if (n == 4) FormatLocaleString(info->filename,MagickPathExtent,"%s:",t[3]);
          double start=Now();
          Image *image=BlobToImage(info,blob,length,e);
          double elapsed=Now()-start;
          bad=Failed(e);
          if (image != NULL) DestroyImageList(image);
          DestroyImageInfo(info);
          if (i == 0) continue;
          samples[count++]=elapsed; total+=elapsed;
        }
        if (!bad) Report(samples,count,"");
        if (blob != NULL) RelinquishMagickMemory(blob);
      }
    else if (strcmp(t[0],"benchwrite") == 0 && n >= 4)
      {
        Image *in=LoadInput(t[1],e);
        if (in != NULL)
          {
            double budget=atof(t[3]),total=0;
            int count=0,bad=0;
            size_t length=0;
            MagickCLI *cli=Apply(in,n-4,t+4,e);
            ImageInfo *info=CloneImageInfo(cli->wand.image_info);
            CopyMagickString(info->magick,t[2],MagickPathExtent);
            for (int i=0; !bad && count < MaxSamples && (total < budget || count < 3); i++)
            {
              Image *images=CloneImageList(cli->wand.images,cli->wand.exception);
              for (Image *p=images; p != NULL; p=GetNextImageInList(p))
                CopyMagickString(p->magick,t[2],MagickPathExtent);
              double start=Now();
              void *blob=ImagesToBlob(info,images,&length,cli->wand.exception);
              double elapsed=Now()-start;
              bad=Failed(cli->wand.exception);
              if (blob != NULL) RelinquishMagickMemory(blob);
              DestroyImageList(images);
              if (i == 0) continue;
              samples[count++]=elapsed; total+=elapsed;
            }
            char extra[64];
            snprintf(extra,sizeof(extra)," %zu",length);
            if (!bad) Report(samples,count,extra);
            DestroyImageInfo(info);
            Finish(cli);
            continue;
          }
      }
    else printf("err bad command %s\n",t[0]);
    DestroyExceptionInfo(e);
  }
  free(line);
  MagickWandTerminus();
  return 0;
}
