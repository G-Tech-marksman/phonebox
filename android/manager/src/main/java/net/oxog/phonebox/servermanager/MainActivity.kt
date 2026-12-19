package net.oxog.phonebox.servermanager

import android.app.Activity
import android.content.Intent
import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast

/**
 * Native multi-server home for PhoneBox Server Manager.
 * Does not embed or navigate to the HTML Settings website.
 */
class MainActivity : Activity() {
    private lateinit var store: ServerStore
    private lateinit var listBox: LinearLayout
    private lateinit var empty: TextView
    private lateinit var inputName: EditText
    private lateinit var inputHost: EditText
    private lateinit var inputPort: EditText
    private lateinit var addError: TextView

    private var servers: MutableList<ManagedServer> = mutableListOf()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)
        store = ServerStore(this)
        listBox = findViewById(R.id.serverList)
        empty = findViewById(R.id.empty)
        inputName = findViewById(R.id.inputName)
        inputHost = findViewById(R.id.inputHost)
        inputPort = findViewById(R.id.inputPort)
        addError = findViewById(R.id.addError)
        findViewById<Button>(R.id.btnAdd).setOnClickListener { addServer() }
    }

    override fun onResume() {
        super.onResume()
        servers = store.load()
        render()
    }

    private fun render() {
        listBox.removeAllViews()
        empty.visibility = if (servers.isEmpty()) View.VISIBLE else View.GONE
        val inflater = LayoutInflater.from(this)
        for (s in servers) {
            val row = inflater.inflate(R.layout.item_server, listBox, false)
            row.findViewById<TextView>(R.id.serverName).text = s.label()
            row.findViewById<TextView>(R.id.serverAddr).text = s.address()
            row.findViewById<Button>(R.id.btnOpen).setOnClickListener {
                // Full Settings website for this agent, with a native side menu (all sections).
                startActivity(
                    Intent(this, SettingsShellActivity::class.java)
                        .putExtra(SettingsShellActivity.EXTRA_ID, s.id)
                        .putExtra(SettingsShellActivity.EXTRA_NAME, s.name)
                        .putExtra(SettingsShellActivity.EXTRA_HOST, s.host)
                        .putExtra(SettingsShellActivity.EXTRA_PORT, s.port),
                )
            }
            row.findViewById<Button>(R.id.btnRemove).setOnClickListener {
                servers = servers.filter { it.id != s.id }.toMutableList()
                store.save(servers)
                render()
            }
            listBox.addView(row)
        }
    }

    private fun addServer() {
        addError.text = ""
        val host = inputHost.text.toString().trim()
        val name = inputName.text.toString().trim()
        val port = ServerStore.clampPort(inputPort.text.toString().toIntOrNull() ?: ServerStore.DEFAULT_PORT)
        if (host.isEmpty()) {
            addError.setText(R.string.err_host_required)
            return
        }
        if (servers.any { it.host.equals(host, true) && it.port == port }) {
            addError.setText(R.string.err_already_listed)
            return
        }
        servers.add(ManagedServer(ServerStore.newId(), name, host, port))
        store.save(servers)
        inputHost.setText("")
        inputName.setText("")
        inputPort.setText(ServerStore.DEFAULT_PORT.toString())
        Toast.makeText(this, R.string.server_added, Toast.LENGTH_SHORT).show()
        render()
    }
}
