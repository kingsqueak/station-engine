/*
 * sdrplay_api.h: the interface of SDRplay's API 3.15, as simplersp provides it.
 *
 * Written anew from SDRplay's published "Software Defined Radio API", revision 3.15.
 * This is not SDRplay's header. Names, values and layouts have to be theirs, so that
 * programs made for their library run with this one. The comments say how simplersp
 * treats a field; doc/simplersp-spec.md has the details.
 *
 * SPDX-License-Identifier: GPL-2.0-or-later
 */

#ifndef SIMPLERSP_SDRPLAY_API_H
#define SIMPLERSP_SDRPLAY_API_H

/* The same definition as in windows.h, which this header therefore does not need */
typedef void *HANDLE;

#if defined(_WIN32)
#define SIMPLERSP_CALL __cdecl
#else
#define SIMPLERSP_CALL
#endif

#ifdef __cplusplus
extern "C" {
#endif

/* ------------------------------------------------------------------ */
/* Constants                                                           */
/* ------------------------------------------------------------------ */

/* Programs compare this with what sdrplay_api_ApiVersion() gives */
#define SDRPLAY_API_VERSION                  (float)(3.15)

#define SDRPLAY_MAX_DEVICES                  (16)
#define SDRPLAY_MAX_TUNERS_PER_DEVICE        (2)
#define SDRPLAY_MAX_SER_NO_LEN               (64)
#define SDRPLAY_MAX_ROOT_NM_LEN              (32)

/* sdrplay_api_DeviceT.hwVer */
#define SDRPLAY_RSP1_ID                      (1)
#define SDRPLAY_RSP1A_ID                     (255)
#define SDRPLAY_RSP2_ID                      (2)
#define SDRPLAY_RSPduo_ID                    (3)
#define SDRPLAY_RSPdx_ID                     (4)
#define SDRPLAY_RSP1B_ID                     (6)
#define SDRPLAY_RSPdxR2_ID                   (7)

/* The most IF gain reduction, dB */
#define MAX_BB_GR                            (59)

/* LNA states by model and band */
#define RSPIA_NUM_LNA_STATES                 10
#define RSPIA_NUM_LNA_STATES_AM              7
#define RSPIA_NUM_LNA_STATES_LBAND           9

#define RSPII_NUM_LNA_STATES                 9
#define RSPII_NUM_LNA_STATES_AMPORT          5
#define RSPII_NUM_LNA_STATES_420MHZ          6

#define RSPDUO_NUM_LNA_STATES                10
#define RSPDUO_NUM_LNA_STATES_AMPORT         5
#define RSPDUO_NUM_LNA_STATES_AM             7
#define RSPDUO_NUM_LNA_STATES_LBAND          9

#define RSPDX_NUM_LNA_STATES                 28
#define RSPDX_NUM_LNA_STATES_AMPORT2_0_12    19
#define RSPDX_NUM_LNA_STATES_AMPORT2_12_50   20
#define RSPDX_NUM_LNA_STATES_AMPORT2_50_60   25
#define RSPDX_NUM_LNA_STATES_VHF_BAND3       27
#define RSPDX_NUM_LNA_STATES_420MHZ          21
#define RSPDX_NUM_LNA_STATES_LBAND           19
#define RSPDX_NUM_LNA_STATES_DX              22

/* ------------------------------------------------------------------ */
/* Errors, logging and reasons for an update                           */
/* ------------------------------------------------------------------ */

typedef enum
{
    sdrplay_api_Success               = 0,
    sdrplay_api_Fail                  = 1,
    sdrplay_api_InvalidParam          = 2,
    sdrplay_api_OutOfRange            = 3,
    sdrplay_api_GainUpdateError       = 4,
    sdrplay_api_RfUpdateError         = 5,
    sdrplay_api_FsUpdateError         = 6,
    sdrplay_api_HwError               = 7,
    sdrplay_api_AliasingError         = 8,
    sdrplay_api_AlreadyInitialised    = 9,
    sdrplay_api_NotInitialised        = 10,
    sdrplay_api_NotEnabled            = 11,
    sdrplay_api_HwVerError            = 12,
    sdrplay_api_OutOfMemError         = 13,
    sdrplay_api_ServiceNotResponding  = 14,
    sdrplay_api_StartPending          = 15,
    sdrplay_api_StopPending           = 16,
    sdrplay_api_InvalidMode           = 17,
    sdrplay_api_FailedVerification1   = 18,
    sdrplay_api_FailedVerification2   = 19,
    sdrplay_api_FailedVerification3   = 20,
    sdrplay_api_FailedVerification4   = 21,
    sdrplay_api_FailedVerification5   = 22,
    sdrplay_api_FailedVerification6   = 23,
    sdrplay_api_InvalidServiceVersion = 24
} sdrplay_api_ErrT;

typedef enum
{
    sdrplay_api_DbgLvl_Disable = 0,
    sdrplay_api_DbgLvl_Verbose = 1,
    sdrplay_api_DbgLvl_Warning = 2,
    sdrplay_api_DbgLvl_Error   = 3,
    sdrplay_api_DbgLvl_Message = 4
} sdrplay_api_DbgLvl_t;

/* One bit each, to be or'ed together */
typedef enum
{
    sdrplay_api_Update_None                        = 0x00000000,

    /* the whole receiver */
    sdrplay_api_Update_Dev_Fs                      = 0x00000001,
    sdrplay_api_Update_Dev_Ppm                     = 0x00000002,
    sdrplay_api_Update_Dev_SyncUpdate              = 0x00000004,
    sdrplay_api_Update_Dev_ResetFlags              = 0x00000008,

    sdrplay_api_Update_Rsp1a_BiasTControl          = 0x00000010,
    sdrplay_api_Update_Rsp1a_RfNotchControl        = 0x00000020,
    sdrplay_api_Update_Rsp1a_RfDabNotchControl     = 0x00000040,

    sdrplay_api_Update_Rsp2_BiasTControl           = 0x00000080,
    sdrplay_api_Update_Rsp2_AmPortSelect           = 0x00000100,
    sdrplay_api_Update_Rsp2_AntennaControl         = 0x00000200,
    sdrplay_api_Update_Rsp2_RfNotchControl         = 0x00000400,
    sdrplay_api_Update_Rsp2_ExtRefControl          = 0x00000800,

    sdrplay_api_Update_RspDuo_ExtRefControl        = 0x00001000,

    sdrplay_api_Update_Master_Spare_1              = 0x00002000,
    sdrplay_api_Update_Master_Spare_2              = 0x00004000,

    /* one tuner */
    sdrplay_api_Update_Tuner_Gr                    = 0x00008000,
    sdrplay_api_Update_Tuner_GrLimits              = 0x00010000,
    sdrplay_api_Update_Tuner_Frf                   = 0x00020000,
    sdrplay_api_Update_Tuner_BwType                = 0x00040000,
    sdrplay_api_Update_Tuner_IfType                = 0x00080000,
    sdrplay_api_Update_Tuner_DcOffset              = 0x00100000,
    sdrplay_api_Update_Tuner_LoMode                = 0x00200000,

    sdrplay_api_Update_Ctrl_DCoffsetIQimbalance    = 0x00400000,
    sdrplay_api_Update_Ctrl_Decimation             = 0x00800000,
    sdrplay_api_Update_Ctrl_Agc                    = 0x01000000,
    sdrplay_api_Update_Ctrl_AdsbMode               = 0x02000000,
    sdrplay_api_Update_Ctrl_OverloadMsgAck         = 0x04000000,

    sdrplay_api_Update_RspDuo_BiasTControl         = 0x08000000,
    sdrplay_api_Update_RspDuo_AmPortSelect         = 0x10000000,
    sdrplay_api_Update_RspDuo_Tuner1AmNotchControl = 0x20000000,
    sdrplay_api_Update_RspDuo_RfNotchControl       = 0x40000000,
    sdrplay_api_Update_RspDuo_RfDabNotchControl    = 0x80000000
} sdrplay_api_ReasonForUpdateT;

typedef enum
{
    sdrplay_api_Update_Ext1_None                   = 0x00000000,
    sdrplay_api_Update_RspDx_HdrEnable             = 0x00000001,
    sdrplay_api_Update_RspDx_BiasTControl          = 0x00000002,
    sdrplay_api_Update_RspDx_AntennaControl        = 0x00000004,
    sdrplay_api_Update_RspDx_RfNotchControl        = 0x00000008,
    sdrplay_api_Update_RspDx_RfDabNotchControl     = 0x00000010,
    sdrplay_api_Update_RspDx_HdrBw                 = 0x00000020,
    sdrplay_api_Update_RspDuo_ResetSlaveFlags      = 0x00000040
} sdrplay_api_ReasonForUpdateExtension1T;

/* ------------------------------------------------------------------ */
/* The whole receiver                                                  */
/* ------------------------------------------------------------------ */

typedef enum
{
    sdrplay_api_ISOCH = 0,
    sdrplay_api_BULK  = 1
} sdrplay_api_TransferModeT;

typedef struct
{
    double        fsHz;       /* 2000000.0: samples per second at the converters */
    unsigned char syncUpdate; /* 0: anything else is refused */
    unsigned char reCal;      /* 0: no effect */
} sdrplay_api_FsFreqT;

/* Synchronous updates are not provided: anything but 0 is refused */
typedef struct
{
    unsigned int sampleNum;   /* 0 */
    unsigned int period;      /* 0 */
} sdrplay_api_SyncUpdateT;

/* No effect */
typedef struct
{
    unsigned char resetGainUpdate; /* 0 */
    unsigned char resetRfUpdate;   /* 0 */
    unsigned char resetFsUpdate;   /* 0 */
} sdrplay_api_ResetFlagsT;

/* RSP1A and RSP1B */
typedef struct
{
    unsigned char rfNotchEnable;    /* 0 */
    unsigned char rfDabNotchEnable; /* 0 */
} sdrplay_api_Rsp1aParamsT;

typedef struct
{
    unsigned char biasTEnable;      /* 0 */
} sdrplay_api_Rsp1aTunerParamsT;

/* RSP2 and RSP2pro */
typedef enum
{
    sdrplay_api_Rsp2_ANTENNA_A = 5,
    sdrplay_api_Rsp2_ANTENNA_B = 6
} sdrplay_api_Rsp2_AntennaSelectT;

typedef enum
{
    sdrplay_api_Rsp2_AMPORT_1 = 1,  /* the Hi-Z input */
    sdrplay_api_Rsp2_AMPORT_2 = 0   /* the antenna antennaSel names */
} sdrplay_api_Rsp2_AmPortSelectT;

typedef struct
{
    unsigned char extRefOutputEn;   /* 0 */
} sdrplay_api_Rsp2ParamsT;

typedef struct
{
    unsigned char                   biasTEnable;   /* 0 */
    sdrplay_api_Rsp2_AmPortSelectT  amPortSel;     /* sdrplay_api_Rsp2_AMPORT_2 */
    sdrplay_api_Rsp2_AntennaSelectT antennaSel;    /* sdrplay_api_Rsp2_ANTENNA_A */
    unsigned char                   rfNotchEnable; /* 0 */
} sdrplay_api_Rsp2TunerParamsT;

/* RSPduo */
typedef enum
{
    sdrplay_api_RspDuoMode_Unknown      = 0,
    sdrplay_api_RspDuoMode_Single_Tuner = 1,
    sdrplay_api_RspDuoMode_Dual_Tuner   = 2,
    sdrplay_api_RspDuoMode_Master       = 4, /* not provided */
    sdrplay_api_RspDuoMode_Slave        = 8  /* not provided */
} sdrplay_api_RspDuoModeT;

typedef enum
{
    sdrplay_api_RspDuo_AMPORT_1 = 1, /* the Hi-Z input */
    sdrplay_api_RspDuo_AMPORT_2 = 0  /* the 50 ohm input */
} sdrplay_api_RspDuo_AmPortSelectT;

typedef struct
{
    int extRefOutputEn;             /* 0 */
} sdrplay_api_RspDuoParamsT;

/* No effect */
typedef struct
{
    unsigned char resetGainUpdate;  /* 0 */
    unsigned char resetRfUpdate;    /* 0 */
} sdrplay_api_RspDuo_ResetSlaveFlagsT;

typedef struct
{
    unsigned char                       biasTEnable;         /* 0 */
    sdrplay_api_RspDuo_AmPortSelectT    tuner1AmPortSel;     /* sdrplay_api_RspDuo_AMPORT_2 */
    unsigned char                       tuner1AmNotchEnable; /* 0 */
    unsigned char                       rfNotchEnable;       /* 0 */
    unsigned char                       rfDabNotchEnable;    /* 0 */
    sdrplay_api_RspDuo_ResetSlaveFlagsT resetSlaveFlags;
} sdrplay_api_RspDuoTunerParamsT;

/* RSPdx and RSPdxR2 */
typedef enum
{
    sdrplay_api_RspDx_ANTENNA_A = 0,
    sdrplay_api_RspDx_ANTENNA_B = 1,
    sdrplay_api_RspDx_ANTENNA_C = 2
} sdrplay_api_RspDx_AntennaSelectT;

typedef enum
{
    sdrplay_api_RspDx_HDRMODE_BW_0_200 = 0,
    sdrplay_api_RspDx_HDRMODE_BW_0_500 = 1,
    sdrplay_api_RspDx_HDRMODE_BW_1_200 = 2,
    sdrplay_api_RspDx_HDRMODE_BW_1_700 = 3
} sdrplay_api_RspDx_HdrModeBwT;

typedef struct
{
    unsigned char                    hdrEnable;        /* 0 */
    unsigned char                    biasTEnable;      /* 0 */
    sdrplay_api_RspDx_AntennaSelectT antennaSel;       /* sdrplay_api_RspDx_ANTENNA_A */
    unsigned char                    rfNotchEnable;    /* 0 */
    unsigned char                    rfDabNotchEnable; /* 0 */
} sdrplay_api_RspDxParamsT;

typedef struct
{
    sdrplay_api_RspDx_HdrModeBwT hdrBw; /* sdrplay_api_RspDx_HDRMODE_BW_1_700 */
} sdrplay_api_RspDxTunerParamsT;

typedef struct
{
    double                    ppm;           /* 0.0 */
    sdrplay_api_FsFreqT       fsFreq;
    sdrplay_api_SyncUpdateT   syncUpdate;
    sdrplay_api_ResetFlagsT   resetFlags;
    sdrplay_api_TransferModeT mode;          /* sdrplay_api_ISOCH */
    unsigned int              samplesPerPkt; /* 0: filled in by the library */
    sdrplay_api_Rsp1aParamsT  rsp1aParams;
    sdrplay_api_Rsp2ParamsT   rsp2Params;
    sdrplay_api_RspDuoParamsT rspDuoParams;
    sdrplay_api_RspDxParamsT  rspDxParams;
} sdrplay_api_DevParamsT;

/* ------------------------------------------------------------------ */
/* One tuner                                                           */
/* ------------------------------------------------------------------ */

/* kHz, whatever the type's name says */
typedef enum
{
    sdrplay_api_BW_Undefined = 0,
    sdrplay_api_BW_0_200     = 200,
    sdrplay_api_BW_0_300     = 300,
    sdrplay_api_BW_0_600     = 600,
    sdrplay_api_BW_1_536     = 1536,
    sdrplay_api_BW_5_000     = 5000,
    sdrplay_api_BW_6_000     = 6000,
    sdrplay_api_BW_7_000     = 7000,
    sdrplay_api_BW_8_000     = 8000
} sdrplay_api_Bw_MHzT;

typedef enum
{
    sdrplay_api_IF_Undefined = -1,
    sdrplay_api_IF_Zero      = 0,
    sdrplay_api_IF_0_450     = 450,
    sdrplay_api_IF_1_620     = 1620,
    sdrplay_api_IF_2_048     = 2048
} sdrplay_api_If_kHzT;

typedef enum
{
    sdrplay_api_LO_Undefined = 0,
    sdrplay_api_LO_Auto      = 1,
    sdrplay_api_LO_120MHz    = 2,
    sdrplay_api_LO_144MHz    = 3,
    sdrplay_api_LO_168MHz    = 4
} sdrplay_api_LoModeT;

typedef enum
{
    sdrplay_api_EXTENDED_MIN_GR = 0,
    sdrplay_api_NORMAL_MIN_GR   = 20
} sdrplay_api_MinGainReductionT;

typedef enum
{
    sdrplay_api_Tuner_Neither = 0,
    sdrplay_api_Tuner_A       = 1,
    sdrplay_api_Tuner_B       = 2,
    sdrplay_api_Tuner_Both    = 3
} sdrplay_api_TunerSelectT;

/* dB, filled in by the library */
typedef struct
{
    float curr;
    float max;
    float min;
} sdrplay_api_GainValuesT;

typedef struct
{
    int                           gRdB;       /* 50: IF gain reduction, dB */
    unsigned char                 LNAstate;   /* 0: the most gain */
    unsigned char                 syncUpdate; /* 0: anything else is refused */
    sdrplay_api_MinGainReductionT minGr;      /* sdrplay_api_NORMAL_MIN_GR */
    sdrplay_api_GainValuesT       gainVals;
} sdrplay_api_GainT;

typedef struct
{
    double        rfHz;       /* 200000000.0 */
    unsigned char syncUpdate; /* 0: anything else is refused */
} sdrplay_api_RfFreqT;

/* No effect */
typedef struct
{
    unsigned char dcCal;           /* 3 */
    unsigned char speedUp;         /* 0 */
    int           trackTime;       /* 1 */
    int           refreshRateTime; /* 2048 */
} sdrplay_api_DcOffsetTunerT;

typedef struct
{
    sdrplay_api_Bw_MHzT        bwType; /* sdrplay_api_BW_0_200 */
    sdrplay_api_If_kHzT        ifType; /* sdrplay_api_IF_Zero */
    sdrplay_api_LoModeT        loMode; /* sdrplay_api_LO_Auto: anything else is refused */
    sdrplay_api_GainT          gain;
    sdrplay_api_RfFreqT        rfFreq;
    sdrplay_api_DcOffsetTunerT dcOffsetTuner;
} sdrplay_api_TunerParamsT;

/* ------------------------------------------------------------------ */
/* Processing in the library                                           */
/* ------------------------------------------------------------------ */

typedef enum
{
    sdrplay_api_AGC_DISABLE = 0,
    sdrplay_api_AGC_100HZ   = 1,
    sdrplay_api_AGC_50HZ    = 2,
    sdrplay_api_AGC_5HZ     = 3,
    sdrplay_api_AGC_CTRL_EN = 4  /* by the times and the threshold in sdrplay_api_AgcT */
} sdrplay_api_AgcControlT;

/* Not provided: anything but the first is refused */
typedef enum
{
    sdrplay_api_ADSB_DECIMATION                  = 0,
    sdrplay_api_ADSB_NO_DECIMATION_LOWPASS       = 1,
    sdrplay_api_ADSB_NO_DECIMATION_BANDPASS_2MHZ = 2,
    sdrplay_api_ADSB_NO_DECIMATION_BANDPASS_3MHZ = 3
} sdrplay_api_AdsbModeT;

typedef struct
{
    unsigned char DCenable; /* 1 */
    unsigned char IQenable; /* 1 */
} sdrplay_api_DcOffsetT;

typedef struct
{
    unsigned char enable;           /* 0 */
    unsigned char decimationFactor; /* 1: 1, 2, 4, 8, 16 or 32 */
    unsigned char wideBandSignal;   /* 0: both values give the same filters */
} sdrplay_api_DecimationT;

typedef struct
{
    sdrplay_api_AgcControlT enable;             /* sdrplay_api_AGC_50HZ */
    int                     setPoint_dBfs;      /* -60 */
    unsigned short          attack_ms;          /* 0 */
    unsigned short          decay_ms;           /* 0 */
    unsigned short          decay_delay_ms;     /* 0 */
    unsigned short          decay_threshold_dB; /* 0 */
    int                     syncUpdate;         /* 0: anything else is refused */
} sdrplay_api_AgcT;

typedef struct
{
    sdrplay_api_DcOffsetT   dcOffset;
    sdrplay_api_DecimationT decimation;
    sdrplay_api_AgcT        agc;
    sdrplay_api_AdsbModeT   adsbMode; /* sdrplay_api_ADSB_DECIMATION */
} sdrplay_api_ControlParamsT;

typedef struct
{
    sdrplay_api_TunerParamsT       tunerParams;
    sdrplay_api_ControlParamsT     ctrlParams;
    sdrplay_api_Rsp1aTunerParamsT  rsp1aTunerParams;
    sdrplay_api_Rsp2TunerParamsT   rsp2TunerParams;
    sdrplay_api_RspDuoTunerParamsT rspDuoTunerParams;
    sdrplay_api_RspDxTunerParamsT  rspDxTunerParams;
} sdrplay_api_RxChannelParamsT;

/* ------------------------------------------------------------------ */
/* Callbacks                                                           */
/* ------------------------------------------------------------------ */

typedef enum
{
    sdrplay_api_Overload_Detected  = 0,
    sdrplay_api_Overload_Corrected = 1
} sdrplay_api_PowerOverloadCbEventIdT;

typedef enum
{
    sdrplay_api_MasterInitialised    = 0,
    sdrplay_api_SlaveAttached        = 1,
    sdrplay_api_SlaveDetached        = 2,
    sdrplay_api_SlaveInitialised     = 3,
    sdrplay_api_SlaveUninitialised   = 4,
    sdrplay_api_MasterDllDisappeared = 5,
    sdrplay_api_SlaveDllDisappeared  = 6
} sdrplay_api_RspDuoModeCbEventIdT;

typedef enum
{
    sdrplay_api_GainChange          = 0,
    sdrplay_api_PowerOverloadChange = 1,
    sdrplay_api_DeviceRemoved       = 2,
    sdrplay_api_RspDuoModeChange    = 3,
    sdrplay_api_DeviceFailure       = 4
} sdrplay_api_EventT;

typedef struct
{
    unsigned int gRdB;     /* IF gain reduction in force, dB */
    unsigned int lnaGRdB;  /* the LNA state's reduction, dB */
    double       currGain; /* the whole gain, dB */
} sdrplay_api_GainCbParamT;

typedef struct
{
    sdrplay_api_PowerOverloadCbEventIdT powerOverloadChangeType;
} sdrplay_api_PowerOverloadCbParamT;

typedef struct
{
    sdrplay_api_RspDuoModeCbEventIdT modeChangeType;
} sdrplay_api_RspDuoModeCbParamT;

typedef union
{
    sdrplay_api_GainCbParamT          gainParams;
    sdrplay_api_PowerOverloadCbParamT powerOverloadParams;
    sdrplay_api_RspDuoModeCbParamT    rspDuoModeParams;
} sdrplay_api_EventParamsT;

typedef struct
{
    unsigned int firstSampleNum; /* counts delivered samples, jumps by those missing */
    int          grChanged;      /* 1 on the first block with the new setting */
    int          rfChanged;
    int          fsChanged;
    unsigned int numSamples;
} sdrplay_api_StreamCbParamsT;

typedef void (SIMPLERSP_CALL *sdrplay_api_StreamCallback_t)(short *xi, short *xq,
                                                            sdrplay_api_StreamCbParamsT *params,
                                                            unsigned int numSamples, unsigned int reset,
                                                            void *cbContext);
typedef void (SIMPLERSP_CALL *sdrplay_api_EventCallback_t)(sdrplay_api_EventT eventId,
                                                           sdrplay_api_TunerSelectT tuner,
                                                           sdrplay_api_EventParamsT *params,
                                                           void *cbContext);

typedef struct
{
    sdrplay_api_StreamCallback_t StreamACbFn;
    sdrplay_api_StreamCallback_t StreamBCbFn; /* tuner B, in dual tuner mode only */
    sdrplay_api_EventCallback_t  EventCbFn;
} sdrplay_api_CallbackFnsT;

/* ------------------------------------------------------------------ */
/* Receivers, their parameters, and error reports                      */
/* ------------------------------------------------------------------ */

typedef struct
{
    char                     SerNo[SDRPLAY_MAX_SER_NO_LEN];
    unsigned char            hwVer;            /* SDRPLAY_..._ID */
    sdrplay_api_TunerSelectT tuner;            /* listed: those there are. To select: the one wanted */
    sdrplay_api_RspDuoModeT  rspDuoMode;       /* RSPduo. Listed: the modes there are, or'ed. To select: one */
    unsigned char            valid;            /* 1: can be selected */
    double                   rspDuoSampleFreq; /* RSPduo */
    HANDLE                   dev;              /* filled in by sdrplay_api_SelectDevice() */
} sdrplay_api_DeviceT;

typedef struct
{
    sdrplay_api_DevParamsT       *devParams;
    sdrplay_api_RxChannelParamsT *rxChannelA;
    sdrplay_api_RxChannelParamsT *rxChannelB; /* NULL but on the RSPduo */
} sdrplay_api_DeviceParamsT;

typedef struct
{
    char file[256];
    char function[256];
    int  line;
    char message[1024];
} sdrplay_api_ErrorInfoT;

/* ------------------------------------------------------------------ */
/* Functions                                                           */
/* ------------------------------------------------------------------ */

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_Open(void);
sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_Close(void);
sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_ApiVersion(float *apiVer);
sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_LockDeviceApi(void);
sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_UnlockDeviceApi(void);
sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_GetDevices(sdrplay_api_DeviceT *devices, unsigned int *numDevs,
                                                       unsigned int maxDevs);
sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_SelectDevice(sdrplay_api_DeviceT *device);
sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_ReleaseDevice(sdrplay_api_DeviceT *device);

const char *SIMPLERSP_CALL sdrplay_api_GetErrorString(sdrplay_api_ErrT err);

/* What these two give is the calling thread's own, until it calls either again */
sdrplay_api_ErrorInfoT *SIMPLERSP_CALL sdrplay_api_GetLastError(sdrplay_api_DeviceT *device);
sdrplay_api_ErrorInfoT *SIMPLERSP_CALL sdrplay_api_GetLastErrorByType(sdrplay_api_DeviceT *device, int type,
                                                                      unsigned long long *time);

sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_DisableHeartbeat(void);
sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_DebugEnable(HANDLE dev, sdrplay_api_DbgLvl_t enable);
sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_GetDeviceParams(HANDLE dev, sdrplay_api_DeviceParamsT **deviceParams);
sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_Init(HANDLE dev, sdrplay_api_CallbackFnsT *callbackFns,
                                                 void *cbContext);
sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_Uninit(HANDLE dev);
sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_Update(HANDLE dev, sdrplay_api_TunerSelectT tuner,
                                                   sdrplay_api_ReasonForUpdateT reasonForUpdate,
                                                   sdrplay_api_ReasonForUpdateExtension1T reasonForUpdateExt1);
sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_SwapRspDuoActiveTuner(HANDLE dev, sdrplay_api_TunerSelectT *currentTuner,
                                                                  sdrplay_api_RspDuo_AmPortSelectT tuner1AmPortSel);
sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_SwapRspDuoDualTunerModeSampleRate(HANDLE dev, double *currentSampleRate,
                                                                              double newSampleRate);
sdrplay_api_ErrT SIMPLERSP_CALL sdrplay_api_SwapRspDuoMode(sdrplay_api_DeviceT *currDevice,
                                                           sdrplay_api_DeviceParamsT **deviceParams,
                                                           sdrplay_api_RspDuoModeT rspDuoMode, double sampleRate,
                                                           sdrplay_api_TunerSelectT tuner, sdrplay_api_Bw_MHzT bwType,
                                                           sdrplay_api_If_kHzT ifType,
                                                           sdrplay_api_RspDuo_AmPortSelectT tuner1AmPortSel);

/* Pointers to them, for programs that load the library at run time */
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_Open_t)(void);
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_Close_t)(void);
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_ApiVersion_t)(float *);
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_LockDeviceApi_t)(void);
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_UnlockDeviceApi_t)(void);
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_GetDevices_t)(sdrplay_api_DeviceT *, unsigned int *,
                                                                    unsigned int);
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_SelectDevice_t)(sdrplay_api_DeviceT *);
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_ReleaseDevice_t)(sdrplay_api_DeviceT *);
typedef const char *(SIMPLERSP_CALL *sdrplay_api_GetErrorString_t)(sdrplay_api_ErrT);
typedef sdrplay_api_ErrorInfoT *(SIMPLERSP_CALL *sdrplay_api_GetLastError_t)(sdrplay_api_DeviceT *);
typedef sdrplay_api_ErrorInfoT *(SIMPLERSP_CALL *sdrplay_api_GetLastErrorByType_t)(sdrplay_api_DeviceT *, int,
                                                                                   unsigned long long *);
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_DisableHeartbeat_t)(void);
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_DebugEnable_t)(HANDLE, sdrplay_api_DbgLvl_t);
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_GetDeviceParams_t)(HANDLE, sdrplay_api_DeviceParamsT **);
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_Init_t)(HANDLE, sdrplay_api_CallbackFnsT *, void *);
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_Uninit_t)(HANDLE);
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_Update_t)(HANDLE, sdrplay_api_TunerSelectT,
                                                                sdrplay_api_ReasonForUpdateT,
                                                                sdrplay_api_ReasonForUpdateExtension1T);
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_SwapRspDuoActiveTuner_t)(HANDLE, sdrplay_api_TunerSelectT *,
                                                                               sdrplay_api_RspDuo_AmPortSelectT);
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_SwapRspDuoDualTunerModeSampleRate_t)(HANDLE, double *, double);
typedef sdrplay_api_ErrT (SIMPLERSP_CALL *sdrplay_api_SwapRspDuoMode_t)(sdrplay_api_DeviceT *,
                                                                        sdrplay_api_DeviceParamsT **,
                                                                        sdrplay_api_RspDuoModeT, double,
                                                                        sdrplay_api_TunerSelectT, sdrplay_api_Bw_MHzT,
                                                                        sdrplay_api_If_kHzT,
                                                                        sdrplay_api_RspDuo_AmPortSelectT);

#ifdef __cplusplus
}
#endif

#endif /* SIMPLERSP_SDRPLAY_API_H */
