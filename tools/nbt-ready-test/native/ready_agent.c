/* SPDX-License-Identifier: MIT
 * QNX 6.5 x86 process inspector and guarded one-shot module loader.
 * Kernel-managed transient breakpoints; never changes firmware files.
 */
#define _LARGEFILE64_SOURCE
#include <stdio.h>
#include <stdlib.h>
#include <stdint.h>
#include <string.h>
#include <errno.h>
#include <fcntl.h>
#include <unistd.h>
#include <signal.h>
#include <time.h>
#include <sys/types.h>
#include <sys/stat.h>
#include <sys/procfs.h>
#include <devctl.h>

#define SWAP_PLT 0x080591b4U
#define DLOPEN_PLT 0x0805a974U
#define MODULE "/fs/ram3/NbtReadyTest/libnbt_ready_once.so"
static int fd=-1,stopped=0,break_set=0,context_saved=0,call_active=0,break_hardware=1,debug_attached=0;
static pthread_t target_tid;
static procfs_greg saved_gpr;
static procfs_fpreg saved_fpr;
static unsigned char stack_copy[256];
static uint32_t stack_address;
static volatile sig_atomic_t interrupted;
static unsigned long long now_ms(void);
static void on_signal(int sig){(void)sig;interrupted=1;}
static void logv(const char *phase,unsigned a,unsigned b) {
    printf("{\"phase\":\"%s\",\"guest_ms\":%llu,\"a\":%u,\"b\":%u}\n",phase,now_ms(),a,b);fflush(stdout);
}
static unsigned long long now_ms(void) {
    struct timespec ts;clock_gettime(CLOCK_MONOTONIC,&ts);
    return (unsigned long long)ts.tv_sec*1000+ts.tv_nsec/1000000;
}
static int ctl(int cmd,void *v,size_t n){int e=devctl(fd,cmd,v,n,0);if(e)logv("devctl_error",(unsigned)cmd,(unsigned)e);return e;}
static int readmem(uint32_t p,void *v,size_t n) {
    return p>=0x00010000U&&(uint64_t)p+n<0xffff0000ULL&&pread(fd,v,n,(off_t)p)==(ssize_t)n;
}
static uint32_t get32(uint32_t p){uint32_t x=0;readmem(p,&x,4);return x;}
static int sigmatch(uint32_t p,const unsigned char *v,size_t n) {
    unsigned char b[32];return n<=sizeof(b)&&readmem(p,b,n)&&!memcmp(b,v,n);
}
static int guard(int pid) {
    union {procfs_debuginfo info;char bytes[4096];} name;procfs_info info;unsigned char initialized=0;unsigned short type=0;uint32_t ctx;
    static const unsigned char ev[]={0x55,0x89,0xe5,0x56,0x53,0x0f,0xb7,0x1d,0x44,0x26,0x9a,0x09};
    static const unsigned char swap[]={0xff,0x25,0xe0,0xe5,0x8b,0x09};
    static const unsigned char load[]={0xff,0x25,0xd0,0xeb,0x8b,0x09};
    memset(&info,0,sizeof(info));memset(&name,0,sizeof(name));
    if(ctl(DCMD_PROC_INFO,&info,sizeof(info))||info.pid!=pid||info.uid!=0)return 0;
    if(ctl(DCMD_PROC_MAPDEBUG_BASE,&name,sizeof(name)))return 0;
    if(!strstr(name.info.path,"HmiMain3D"))return 0;
    if(!sigmatch(0x088e2f92,ev,sizeof(ev))||!sigmatch(SWAP_PLT,swap,sizeof(swap))||!sigmatch(DLOPEN_PLT,load,sizeof(load)))return 0;
    readmem(0x098c0f50,&initialized,1);readmem(0x099a2644,&type,2);ctx=get32(0x098c0f58+0xc4);
    printf("{\"phase\":\"identity\",\"pid\":%d,\"start_time\":%llu,\"threads\":%u,\"legacy_initialized\":%u,\"event_type\":%u,\"context\":%u,\"context_vtable\":%u}\n",
        pid,(unsigned long long)info.start_time,info.num_threads,initialized,type,ctx,get32(ctx));fflush(stdout);
    return initialized&&type&&ctx&&get32(ctx);
}
static int set_break(int remove) {
    procfs_break b;memset(&b,0,sizeof(b));b.type=_DEBUG_BREAK_EXEC|(break_hardware?_DEBUG_BREAK_HW:0);b.addr=SWAP_PLT;b.size=remove?-1:0;
    return ctl(DCMD_PROC_BREAK,&b,sizeof(b));
}
static int resume(pthread_t tid) {
    procfs_run r;memset(&r,0,sizeof(r));
    r.flags=_DEBUG_RUN_CLRFLT|_DEBUG_RUN_CLRSIG|_DEBUG_RUN_CURTID|_DEBUG_RUN_FAULT|_DEBUG_RUN_TRACE;
    r.tid=tid;sigemptyset(&r.trace);sigaddset(&r.trace,SIGTRAP);
    memset(&r.fault,0xff,sizeof(r.fault));
    if(ctl(DCMD_PROC_RUN,&r,sizeof(r)))return -1;stopped=0;return 0;
}
static int wait_break(int ms,procfs_status *status,int only_target) {
    unsigned long long until=now_ms()+ms;
    while(now_ms()<until&&!interrupted) {
        memset(status,0,sizeof(*status));
        if(ctl(DCMD_PROC_STATUS,status,sizeof(*status)))return -1;
        if(status->flags&_DEBUG_FLAG_ISTOP) {
            stopped=1;
            if(status->ip==SWAP_PLT&&(status->flags&_DEBUG_FLAG_TRACE_EXEC)) {
                if(!only_target||status->tid==target_tid)return 0;
                if(resume(status->tid))return -1;
            } else {logv("unexpected_debug_stop",status->why,status->what);return -1;}
        }
        usleep(1000);
    }
    return -1;
}
static int stop_now(void) {
    procfs_status status;memset(&status,0,sizeof(status));
    {int e=ctl(DCMD_PROC_STOP,&status,sizeof(status));if(e){logv("debug_stop_failed",e,0);return -1;}}
    stopped=1;return 0;
}
static int restore_context(void) {
    if(!context_saved)return 0;
    if(ctl(DCMD_PROC_CURTHREAD,&target_tid,sizeof(target_tid)))return -1;
    if(pwrite(fd,stack_copy,sizeof(stack_copy),(off_t)stack_address)!=(ssize_t)sizeof(stack_copy))return -1;
    if(ctl(DCMD_PROC_SETFPREG,&saved_fpr,sizeof(saved_fpr))||ctl(DCMD_PROC_SETGREG,&saved_gpr,sizeof(saved_gpr)))return -1;
    context_saved=0;logv("context_restored",target_tid,0);return 0;
}
int main(int argc,char **argv) {
    int pid,post=0,rc=1;char path[64];uint32_t flags,frame[3],handle;procfs_status status;procfs_greg regs;
    if(argc!=3||(!strcmp(argv[1],"--inspect")?0:strcmp(argv[1],"--load-once"))) {
        fprintf(stderr,"Usage: ready_agent --inspect PID | --load-once PID\n");return 2;
    }
    post=!strcmp(argv[1],"--load-once");pid=atoi(argv[2]);
    if(pid<=1||getuid()!=0){logv("invalid_identity",0,0);return 2;}
    signal(SIGINT,on_signal);signal(SIGTERM,on_signal);signal(SIGHUP,on_signal);signal(SIGPIPE,SIG_IGN);
    snprintf(path,sizeof(path),"/proc/%d/as",pid);fd=open(path,post?O_RDWR:O_RDONLY);
    if(fd<0){logv("proc_open_failed",errno,0);return 3;}
    if(!guard(pid)){logv("guard_rejected",0,0);goto done;}
    if(!post){logv("inspection_passed",0,0);rc=0;goto done;}
    if(access(MODULE,R_OK)){logv("module_missing",0,0);goto done;}
    flags=_DEBUG_FLAG_RLC;
    if(ctl(DCMD_PROC_SET_FLAG,&flags,sizeof(flags))){logv("debug_attach_failed",errno,0);goto done;}
    debug_attached=1;
    if(stop_now())goto done;
    {int e=set_break(0);if(e){logv("hardware_breakpoint_unavailable",e,0);break_hardware=0;e=set_break(0);if(e){logv("breakpoint_unavailable_no_event",e,0);goto done;}logv("kernel_managed_breakpoint",0,0);}}
    break_set=1;
    if(resume(1)||wait_break(5000,&status,0)){logv("display_call_timeout_no_event",0,0);goto done;}
    target_tid=status.tid;logv("display_call_intercepted",target_tid,(unsigned)status.ip);
    if(ctl(DCMD_PROC_CURTHREAD,&target_tid,sizeof(target_tid))||ctl(DCMD_PROC_GETGREG,&saved_gpr,sizeof(saved_gpr))||ctl(DCMD_PROC_GETFPREG,&saved_fpr,sizeof(saved_fpr)))goto done;
    if(saved_gpr.x86.eip!=SWAP_PLT||saved_gpr.x86.esp<0x10000||status.stkbase>saved_gpr.x86.esp-4096) {
        logv("stack_guard_rejected",0,0);goto done;
    }
    stack_address=((saved_gpr.x86.esp-1024)&~15U)-4;
    logv("stack_snapshot",saved_gpr.x86.esp,stack_address);
    if(!readmem(stack_address,stack_copy,sizeof(stack_copy))){logv("stack_read_failed",errno,0);goto done;}
    context_saved=1;frame[0]=SWAP_PLT;frame[1]=stack_address+64;frame[2]=2; /* RTLD_NOW, module has an isolated worker */
    if(pwrite(fd,frame,sizeof(frame),stack_address)!=(ssize_t)sizeof(frame)||pwrite(fd,MODULE,sizeof(MODULE),stack_address+64)!=(ssize_t)sizeof(MODULE))goto done;
    memcpy(&regs,&saved_gpr,sizeof(regs));regs.x86.eip=DLOPEN_PLT;regs.x86.esp=stack_address;
    if(ctl(DCMD_PROC_SETGREG,&regs,sizeof(regs)))goto done;
    call_active=1;logv("loading_temporary_module",0,0);
    if(resume(target_tid)||wait_break(5000,&status,1)) {
        /* A timed-out native loader call cannot safely be unwound. Leave the
         * context for the controller's explicit gateway recovery; never claim
         * that restoring registers would restore loader/allocator state. */
        logv("recovery_required_loader_incomplete",0,0);rc=90;goto done;
    }
    call_active=0;
    if(ctl(DCMD_PROC_CURTHREAD,&target_tid,sizeof(target_tid))||ctl(DCMD_PROC_GETGREG,&regs,sizeof(regs)))goto done;
    handle=regs.x86.eax;
    if(restore_context()){logv("recovery_required_context_restore",0,0);rc=90;goto done;}
    logv(handle?"module_loaded_unarmed":"module_load_failed_no_event",handle,0);rc=handle?0:5;
done:
    if(post&&debug_attached) {
        if(!stopped)stop_now();
        if(call_active) {
            /* Do not run a half-finished call with a fabricated return stack.
             * The Windows controller must reset via ZGW; closing without RLC
             * deliberately keeps the HMI stopped until recovery. */
            flags=_DEBUG_FLAG_RLC;ctl(DCMD_PROC_CLEAR_FLAG,&flags,sizeof(flags));
            if(break_set)set_break(1);
            logv("hmi_held_for_gateway_reset",0,0);rc=90;
        } else {
            if(context_saved&&restore_context()){logv("recovery_required_context_restore",1,0);rc=90;}
            if(break_set&&set_break(1)){logv("recovery_required_breakpoint_remove",0,0);rc=90;}
            if(rc!=90) {
                if(resume(target_tid?target_tid:1)){logv("recovery_required_resume",0,0);rc=90;}
                else logv("debug_detached_hmi_running",0,0);
            }
        }
        if(rc==90){flags=_DEBUG_FLAG_RLC;ctl(DCMD_PROC_CLEAR_FLAG,&flags,sizeof(flags));logv("gateway_reset_required",0,0);}
    }
    close(fd);return rc;
}
