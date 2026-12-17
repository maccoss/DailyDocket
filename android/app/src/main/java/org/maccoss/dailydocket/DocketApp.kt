package org.maccoss.dailydocket

import android.app.Application
import android.content.Context

class DocketApp : Application() {
    val docket: Docket by lazy { Docket(this) }

    override fun onCreate() {
        super.onCreate()
        SyncWorker.schedulePeriodic(this)
    }

    companion object {
        fun docket(context: Context): Docket = (context.applicationContext as DocketApp).docket
    }
}
