/* SPDX-License-Identifier: MIT
 * Experimental one-shot native event module for the single verified HMI build.
 * No event is sent until the Windows controller arms this PID explicitly.
 */
#include <stdio.h>
#include <stdlib.h>
#include <stdint.h>
#include <string.h>
#include <fcntl.h>
#include <unistd.h>
#include <pthread.h>
#include <sys/types.h>
#include <time.h>

#define ROOT "/fs/ram3/NbtReadyTest"
static int memfd=-1;
static char logfile[128];
static void note(const char *phase, unsigned a, unsigned b) {
    FILE *f=fopen(logfile,"a"); if(!f)return;
    struct timespec ts;clock_gettime(CLOCK_MONOTONIC,&ts);
    fprintf(f,"{\"phase\":\"%s\",\"pid\":%d,\"guest_ms\":%llu,\"a\":%u,\"b\":%u}\n",phase,(int)getpid(),(unsigned long long)ts.tv_sec*1000+ts.tv_nsec/1000000,a,b);
    fflush(f); fclose(f);
}
static int rd(uint32_t p, void *v, size_t n) {
    if(p<0x08048000U || (uint64_t)p+n>=0xc0000000ULL)return 0;
    return pread(memfd,v,n,(off_t)p)==(ssize_t)n;
}
static uint32_t u32(uint32_t p) {uint32_t x=0;rd(p,&x,4);return x;}
static unsigned u8(uint32_t p) {unsigned char x=0;rd(p,&x,1);return x;}
static int code(uint32_t p) {return p>=0x080586c4U && p<0x09443000U;}
static int signature(uint32_t p,const unsigned char *v,size_t n) {
    unsigned char buf[32];return n<=sizeof(buf)&&rd(p,buf,n)&&!memcmp(buf,v,n);
}
static void post(void) {
    static const unsigned char create_sig[]={0x55,0x89,0xe5,0x56,0x53,0x0f,0xb7,0x1d,0x44,0x26,0x9a,0x09};
    uint32_t ctx,vt,getter,display,proc,pvt,sendfn,event;unsigned short event_type=0;unsigned char ok;
    if(!signature(0x088e2f92,create_sig,sizeof(create_sig))||!u8(0x098c0f50)||!rd(0x099a2644,&event_type,2)||!event_type) {
        note("guard_rejected",1,0);return;
    }
    ctx=u32(0x098c0f58+0xc4);vt=u32(ctx);getter=u32(vt+0x10);
    if(!ctx||!vt||!code(getter)){note("guard_rejected",2,0);return;}
    display=(uint32_t)((void *(*)(void *,int))(uintptr_t)getter)((void *)(uintptr_t)ctx,0x1f);
    if(!display||!u8(display+0x31)){note("display_not_ready",display,0);return;}
    proc=(uint32_t)((void *(*)(void *,int))(uintptr_t)getter)((void *)(uintptr_t)ctx,0x0e);
    pvt=u32(proc);sendfn=u32(pvt+0x1c);
    if(!proc||!pvt||!code(sendfn)){note("guard_rejected",3,0);return;}
    /* Native CHmiGenMain's autostart-completed flag; never post twice. */
    if(u8(proc+0x108)){note("already_ready",proc,0);return;}
    event=(uint32_t)((void *(*)(void))(uintptr_t)0x088e2f92)();
    if(!event||u32(event)!=0x096bb8d0){note("event_invalid",event,0);return;}
    *(volatile uint32_t *)(uintptr_t)(event+0x10)=3;
    note("posting",event_type,proc);
    ok=((unsigned char(*)(void *,void *))(uintptr_t)sendfn)((void *)(uintptr_t)proc,(void *)(uintptr_t)event);
    note(ok?"posted":"post_rejected",ok,proc);
}
static void *worker(void *unused) {
    int i,pid;char nonce[40],line[96];FILE *f;
    (void)unused;
    snprintf(logfile,sizeof(logfile),ROOT "/module-%d.jsonl",(int)getpid());
    memfd=open("/proc/self/as",O_RDONLY);
    if(memfd<0){note("proc_read_failed",0,0);return 0;}
    note("loaded_waiting_for_arm",0,0);
    for(i=0;i<1800;i++) {
        f=fopen(ROOT "/arm","r");
        if(f) {
            line[0]=0; if(!fgets(line,sizeof(line),f))line[0]=0; fclose(f);
            memset(nonce,0,sizeof(nonce));pid=0;
            if(sscanf(line,"%d %32[0123456789abcdef]",&pid,nonce)==2&&pid==(int)getpid()&&strlen(nonce)==32) {
                note("armed",0,0);post();close(memfd);memfd=-1;return 0;
            }
        }
        usleep(50000);
    }
    note("arm_timeout_no_event",0,0);close(memfd);memfd=-1;return 0;
}
__attribute__((constructor)) static void init(void) {
    pthread_t thread;
    if(!pthread_create(&thread,0,worker,0))pthread_detach(thread);
}
